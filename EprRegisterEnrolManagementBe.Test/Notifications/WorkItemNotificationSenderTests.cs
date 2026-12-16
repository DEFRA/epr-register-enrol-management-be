using System.Security.Claims;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.Notifications;

/// <summary>
/// RA-658: the send-and-record work shared by the re-accreditation and
/// in-year notification hooks. Each case asserts the one audit entry the
/// sender writes and what it did or did not send.
/// </summary>
public class WorkItemNotificationSenderTests
{
    private const string TemplateKey = "InYearDulyMade";
    private const string TemplateId = "98ce4b8e-1a9a-42b5-a2ce-a13bc8b2ee00";

    private static readonly ClaimsPrincipal s_user = new(
        new ClaimsIdentity([new Claim("user:id", "user-1"), new Claim("user:name", "Alice")], "test")
    );

    private readonly INotifyClient _notifyClient = Substitute.For<INotifyClient>();
    private readonly IWorkItemAuditAppender _auditAppender = Substitute.For<IWorkItemAuditAppender>();
    private readonly Guid _workItemId = Guid.NewGuid();

    private WorkItemNotificationSender BuildSut(bool triggerEnabled = true)
    {
        var config = new NotifyConfig { Templates = { [TemplateKey] = TemplateId } };
        if (!triggerEnabled)
        {
            config.TriggersEnabled[TemplateKey] = false;
        }

        return new WorkItemNotificationSender(_notifyClient, _auditAppender, config, NullLogger.Instance);
    }

    private WorkItemNotification BuildNotification(
        string? recipient = "operator@example.com",
        Func<Dictionary<string, string>>? build = null,
        string? reference = "IYC-ORS-1"
    ) =>
        new(
            _workItemId,
            TemplateKey,
            "Application marked duly made",
            "duly-make",
            NotificationRecipientRoles.Operator,
            reference,
            Region: "England",
            MissingRecipientReason: "missing-operator-email",
            ResolveRecipient: () => recipient,
            BuildPersonalisation: build ?? (() => new Dictionary<string, string> { ["reference"] = "IYC-ORS-1" }),
            ExtraDetails: new Dictionary<string, string?> { ["nation"] = "England" }
        );

    private void NotifyReturns(NotifySendResult result) =>
        _notifyClient
            .SendEmailAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(result);

    private Dictionary<string, string?> AssertOneEntry(string action)
    {
        var call = Assert.Single(_auditAppender.ReceivedCalls());
        var args = call.GetArguments();
        Assert.Equal(_workItemId, args[0]);
        Assert.Equal(action, args[1]);
        return Assert.IsType<Dictionary<string, string?>>(args[3]);
    }

    private void AssertNothingSent() =>
        _notifyClient
            .DidNotReceive()
            .SendEmailAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            );

    [Fact]
    public async Task SendAsync_sends_and_records_the_email_content_template_and_context()
    {
        var ct = TestContext.Current.CancellationToken;
        NotifyReturns(NotifySendResult.Success("msg-1", "Subject line", "Body text"));
        _auditAppender
            .AppendAsync(default, default!, default!, default!, default!, ct)
            .ReturnsForAnyArgs(true);

        await BuildSut().SendAsync(BuildNotification(), s_user, ct);

        await _notifyClient
            .Received(1)
            .SendEmailAsync(
                TemplateKey,
                "operator@example.com",
                Arg.Is<Dictionary<string, string>>(p => p["reference"] == "IYC-ORS-1"),
                "IYC-ORS-1",
                "England",
                ct
            );
        var details = AssertOneEntry("notification-sent");
        Assert.Equal(TemplateKey, details["templateKey"]);
        Assert.Equal(TemplateId, details["templateId"]);
        Assert.Equal("operator@example.com", details["recipient"]);
        Assert.Equal("operator", details["recipientRole"]);
        Assert.Equal("duly-make", details["lifecycleEvent"]);
        Assert.Equal("accepted", details["status"]);
        Assert.Equal("msg-1", details["providerMessageId"]);
        Assert.Equal("Subject line", details["emailSubject"]);
        Assert.Equal("Body text", details["emailBody"]);
        Assert.Equal("England", details["nation"]);
        Assert.Equal("IYC-ORS-1", details["reference"]);
    }

    [Fact]
    public async Task SendAsync_records_failed_when_notify_rejects_the_email_and_never_records_it_as_sent()
    {
        var ct = TestContext.Current.CancellationToken;
        NotifyReturns(NotifySendResult.Failure("Notify said no"));

        await BuildSut().SendAsync(BuildNotification(), s_user, ct);

        var details = AssertOneEntry("notification-failed");
        Assert.Equal("failed", details["status"]);
        Assert.Equal("Notify said no", details["errorMessage"]);
        Assert.Equal("operator@example.com", details["recipient"]);
    }

    [Fact]
    public async Task SendAsync_skips_a_disabled_trigger_without_building_or_sending()
    {
        var ct = TestContext.Current.CancellationToken;
        var built = false;

        await BuildSut(triggerEnabled: false)
            .SendAsync(
                BuildNotification(build: () =>
                {
                    built = true;
                    return [];
                }),
                s_user,
                ct
            );

        AssertNothingSent();
        Assert.False(built);
        var details = AssertOneEntry("notification-skipped");
        Assert.Equal("trigger-disabled", details["reason"]);
        Assert.Equal("skipped", details["status"]);
        Assert.Equal(TemplateId, details["templateId"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SendAsync_skips_when_there_is_no_recipient(string? recipient)
    {
        var ct = TestContext.Current.CancellationToken;

        await BuildSut().SendAsync(BuildNotification(recipient), s_user, ct);

        AssertNothingSent();
        var details = AssertOneEntry("notification-skipped");
        Assert.Equal("missing-operator-email", details["reason"]);
        Assert.Equal("skipped", details["status"]);
    }

    [Fact]
    public async Task SendAsync_records_personalisation_failed_when_the_builder_throws()
    {
        var ct = TestContext.Current.CancellationToken;

        await BuildSut()
            .SendAsync(BuildNotification(build: () => throw new InvalidOperationException("boom")), s_user, ct);

        AssertNothingSent();
        var details = AssertOneEntry("notification-failed");
        Assert.Equal("personalisation-failed", details["reason"]);
        Assert.Equal("boom", details["errorMessage"]);
        Assert.Equal("failed", details["status"]);
    }

    [Fact]
    public async Task SendAsync_records_the_reason_a_builder_gives_for_not_sending()
    {
        var ct = TestContext.Current.CancellationToken;

        await BuildSut()
            .SendAsync(
                BuildNotification(
                    reference: null,
                    build: () => throw new NotificationNotSentException("payload has no applicationReference")
                ),
                s_user,
                ct
            );

        AssertNothingSent();
        var details = AssertOneEntry("notification-failed");
        Assert.Equal("payload has no applicationReference", details["reason"]);
        Assert.Null(details["reference"]);
        Assert.False(details.ContainsKey("errorMessage"));
    }

    [Fact]
    public async Task SendAsync_still_returns_when_the_audit_entry_cannot_be_persisted()
    {
        var ct = TestContext.Current.CancellationToken;
        NotifyReturns(NotifySendResult.Failure("down"));
        _auditAppender
            .AppendAsync(default, default!, default!, default!, default!, ct)
            .ReturnsForAnyArgs(false);

        await BuildSut().SendAsync(BuildNotification(), s_user, ct);

        Assert.Single(_auditAppender.ReceivedCalls());
    }

    [Fact]
    public async Task RecordNotSentAsync_writes_a_failed_entry_without_sending()
    {
        var ct = TestContext.Current.CancellationToken;

        await BuildSut().RecordNotSentAsync(BuildNotification(), "payload could not be deserialised", s_user, ct);

        AssertNothingSent();
        var details = AssertOneEntry("notification-failed");
        Assert.Equal("payload could not be deserialised", details["reason"]);
        Assert.Equal("operator", details["recipientRole"]);
    }
}
