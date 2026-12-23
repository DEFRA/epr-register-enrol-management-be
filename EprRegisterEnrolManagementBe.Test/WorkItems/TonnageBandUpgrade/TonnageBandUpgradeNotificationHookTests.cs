using System.Security.Claims;
using EprRegisterEnrolManagementBe.Config;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.Test.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-840: which email each tonnage band upgrade event sends, to whom, with
/// which placeholders, and what is recorded on the work item's history.
/// </summary>
public class TonnageBandUpgradeNotificationHookTests
{
    private static readonly ClaimsPrincipal s_user = new(
        new ClaimsIdentity([new Claim("user:id", "user-1"), new Claim("user:name", "Alice")], "test")
    );

    private static readonly DateTimeOffset s_now = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed record Sent(string TemplateKey, string Recipient, Dictionary<string, string> Personalisation);

    private sealed record Recorded(Guid WorkItemId, string Action, Dictionary<string, string?> Details);

    private readonly INotifyClient _notifyClient = Substitute.For<INotifyClient>();
    private readonly IWorkItemAuditAppender _audit = Substitute.For<IWorkItemAuditAppender>();
    private readonly IRegulatorMailboxResolver _mailbox = Substitute.For<IRegulatorMailboxResolver>();
    private readonly List<Sent> _sent = [];
    private readonly List<Recorded> _recorded = [];

    public TonnageBandUpgradeNotificationHookTests()
    {
        _notifyClient
            .SendEmailAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                _sent.Add(
                    new Sent(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<Dictionary<string, string>>(2))
                );
                return NotifySendResult.Success("msg-1", "Subject", "Body");
            });
        _audit
            .AppendAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, string?>>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                _recorded.Add(
                    new Recorded(call.ArgAt<Guid>(0), call.ArgAt<string>(1), call.ArgAt<Dictionary<string, string?>>(3))
                );
                return true;
            });
        _mailbox.Resolve(Nation.England).Returns("england@example.test");
    }

    private TonnageBandUpgradeNotificationHook BuildSut(NotifyConfig? config = null)
    {
        config ??= new NotifyConfig();
        config.RegulatorNames["England"] = "Environment Agency (EA)";
        foreach (var key in TonnageNotificationTemplates.All)
        {
            config.Templates[key] = $"id-{key}";
        }

        return new TonnageBandUpgradeNotificationHook(
            new WorkItemNotificationSender(_notifyClient, _audit, config, NullLogger.Instance),
            new InYearEmailSettings(
                _mailbox,
                Options.Create(config),
                Options.Create(new CaseManagementConfig { BaseUrl = "https://case-management.example.test/" }),
                Options.Create(new OperatorServiceConfig { BaseUrl = "https://operator.example.test" })
            ),
            new FakeTimeProvider(s_now)
        );
    }

    private static WorkItem Item(
        string typeId = TonnageBandUpgradeType.Id,
        string reference = "IYC-TON-2026-1",
        string? email = "operator@example.com",
        string? fullName = "Olive Operator",
        string nation = "England"
    ) =>
        new()
        {
            TypeId = typeId,
            StateId = "submitted",
            Payload = new BsonDocument
            {
                ["organisationName"] = "Acme Ltd",
                ["registrationReference"] = "R25MA1234",
                ["accreditationReference"] = "A-2026-1",
                ["material"] = "Plastic",
                ["accreditationYear"] = 2026,
                ["nation"] = nation,
                ["applicationReference"] = reference,
                ["submittedBy"] = new BsonDocument { ["fullName"] = fullName ?? "", ["email"] = email ?? "" },
            },
            SubmittedAt = new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc),
        };

    private Task Apply(WorkItem item, string actionId) =>
        BuildSut().OnActionAppliedAsync(item, actionId, "any", s_user, TestContext.Current.CancellationToken);

    private static Task Apply(TonnageBandUpgradeNotificationHook sut, WorkItem item, string actionId) =>
        sut.OnActionAppliedAsync(item, actionId, "any", s_user, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("duly-make", "TonnageDulyMade")]
    [InlineData("confirm-contact-approved", "TonnageApproved")]
    [InlineData("confirm-contact-rejected", "TonnageRefused")]
    public async Task An_operator_event_emails_the_submitter_only(string actionId, string templateKey)
    {
        await Apply(Item(), actionId);

        var sent = Assert.Single(_sent);
        Assert.Equal(templateKey, sent.TemplateKey);
        Assert.Equal("operator@example.com", sent.Recipient);
        Assert.Equal("Olive Operator", sent.Personalisation["contactName"]);
        Assert.Equal("IYC-TON-2026-1", sent.Personalisation["reference"]);
        Assert.Equal("R25MA1234", sent.Personalisation["registration_number"]);
        Assert.Equal("A-2026-1", sent.Personalisation["accreditation_number"]);
        Assert.Equal("Upgrade tonnage", sent.Personalisation["application_type"]);
        Assert.Equal("2026", sent.Personalisation["year"]);
    }

    [Fact]
    public async Task A_blank_submitter_name_falls_back_to_the_organisation_name()
    {
        await Apply(Item(fullName: ""), "duly-make");

        Assert.Equal("Acme Ltd", Assert.Single(_sent).Personalisation["contactName"]);
    }

    [Fact]
    public async Task Duly_made_carries_the_submission_date_and_the_regulator()
    {
        await Apply(Item(), "duly-make");

        var p = Assert.Single(_sent).Personalisation;
        Assert.Equal("1 February 2026", p["submission_date"]);
        Assert.Equal("Environment Agency (EA)", p["regulator_name"]);
        Assert.Equal("england@example.test", p["regulator_email"]);
    }

    [Fact]
    public async Task A_decision_email_carries_the_portal_link()
    {
        await Apply(Item(), "confirm-contact-approved");

        Assert.False(string.IsNullOrEmpty(Assert.Single(_sent).Personalisation["portal_link"]));
    }

    [Fact]
    public async Task Extending_the_sla_sends_the_new_deadline()
    {
        var item = Item();
        item.SlaClock = new WorkItemSlaClock
        {
            StartedAt = new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc),
            TargetDuration = TimeSpan.FromDays(100),
        };

        await Apply(item, "sla-extend");

        var sent = Assert.Single(_sent);
        Assert.Equal("TonnageSlaExtended", sent.TemplateKey);
        Assert.Equal("12 May 2026", sent.Personalisation["sla_deadline"]);
        Assert.Contains("regulator_name", sent.Personalisation.Keys);
        Assert.Contains("regulator_email", sent.Personalisation.Keys);
    }

    [Fact]
    public async Task Extending_the_sla_without_a_deadline_records_a_failure_and_sends_nothing()
    {
        await Apply(Item(), "sla-extend");

        Assert.Empty(_sent);
        Assert.Equal("notification-failed", Assert.Single(_recorded).Action);
    }

    [Fact]
    public async Task Submitting_emails_the_operator_and_the_regulator_once_each()
    {
        var item = Item();

        await BuildSut().OnSubmittedAsync(item, s_user, TestContext.Current.CancellationToken);

        Assert.Equal(2, _sent.Count);
        var operatorEmail = _sent.Single(s => s.TemplateKey == "TonnageSubmitted");
        Assert.Equal("operator@example.com", operatorEmail.Recipient);
        Assert.Equal("10 March 2026", operatorEmail.Personalisation["date"]);
        var regulatorEmail = _sent.Single(s => s.TemplateKey == "TonnageRegulatorSubmission");
        Assert.Equal("england@example.test", regulatorEmail.Recipient);
        Assert.Contains(item.Id.ToString(), regulatorEmail.Personalisation["work_item_link"]);
        Assert.Equal(2, _recorded.Count(r => r.Action == "notification-sent"));
    }

    [Fact]
    public async Task The_two_regulator_name_placeholders_of_the_submission_email_carry_the_same_value()
    {
        await BuildSut().OnSubmittedAsync(Item(), s_user, TestContext.Current.CancellationToken);

        var p = _sent.Single(s => s.TemplateKey == "TonnageSubmitted").Personalisation;
        Assert.Equal("Environment Agency (EA)", p["regulator_name"]);
        Assert.Equal(p["regulator_name"], p["regulatorName"]);
    }

    [Theory]
    [InlineData(WorkItemAssignmentChange.Assigned, "assigned to Bob Officer")]
    [InlineData(WorkItemAssignmentChange.Reassigned, "reassigned to Bob Officer")]
    [InlineData(WorkItemAssignmentChange.Unassigned, "unassigned")]
    public async Task An_assignment_change_emails_the_regulator_with_the_event_and_who_made_it(
        WorkItemAssignmentChange change,
        string expected
    )
    {
        var item = Item();
        item.AssignedToName = change == WorkItemAssignmentChange.Unassigned ? null : "Bob Officer";

        await BuildSut().OnAssignmentChangedAsync(item, change, s_user, TestContext.Current.CancellationToken);

        var sent = Assert.Single(_sent);
        Assert.Equal("TonnageOfficerAssignment", sent.TemplateKey);
        Assert.Equal("england@example.test", sent.Recipient);
        Assert.Equal(expected, sent.Personalisation["assignment_event"]);
        Assert.Equal("Alice", sent.Personalisation["changed_by"]);
    }

    [Fact]
    public async Task A_missing_operator_email_is_recorded_as_skipped()
    {
        await Apply(Item(email: ""), "duly-make");

        Assert.Empty(_sent);
        var recorded = Assert.Single(_recorded);
        Assert.Equal("notification-skipped", recorded.Action);
        Assert.Equal("missing-operator-email", recorded.Details["reason"]);
    }

    [Fact]
    public async Task A_missing_regulator_mailbox_is_recorded_as_skipped()
    {
        await BuildSut()
            .OnAssignmentChangedAsync(
                Item(nation: "Scotland"),
                WorkItemAssignmentChange.Assigned,
                s_user,
                TestContext.Current.CancellationToken
            );

        Assert.Empty(_sent);
        var recorded = Assert.Single(_recorded);
        Assert.Equal("notification-skipped", recorded.Action);
        Assert.Equal("missing-regulator-mailbox", recorded.Details["reason"]);
    }

    [Fact]
    public async Task A_blank_application_reference_records_a_failure_and_sends_nothing()
    {
        await Apply(Item(reference: ""), "duly-make");

        Assert.Empty(_sent);
        var recorded = Assert.Single(_recorded);
        Assert.Equal("notification-failed", recorded.Action);
        Assert.DoesNotContain(_recorded, r => r.Action == "notification-sent");
    }

    [Fact]
    public async Task A_notify_failure_records_a_failure_and_no_sent_entry()
    {
        _notifyClient
            .SendEmailAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, string>>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(NotifySendResult.Failure("boom"));

        await Apply(Item(), "duly-make");

        Assert.Equal("notification-failed", Assert.Single(_recorded).Action);
        Assert.DoesNotContain(_recorded, r => r.Action == "notification-sent");
    }

    [Fact]
    public async Task A_disabled_trigger_skips_only_that_email()
    {
        var config = new NotifyConfig { TriggersEnabled = { ["TonnageDulyMade"] = false } };
        var sut = BuildSut(config);

        await Apply(sut, Item(), "duly-make");
        await Apply(sut, Item(), "confirm-contact-rejected");

        Assert.Equal("TonnageRefused", Assert.Single(_sent).TemplateKey);
        Assert.Contains(
            _recorded,
            r => r.Action == "notification-skipped" && r.Details["reason"] == "trigger-disabled"
        );
    }

    [Theory]
    [InlineData("add-overseas-site")]
    [InlineData("re-accreditation")]
    public async Task Other_work_item_types_send_nothing(string typeId)
    {
        var sut = BuildSut();
        var item = Item(typeId);
        var ct = TestContext.Current.CancellationToken;

        await Apply(sut, item, "duly-make");
        await Apply(sut, item, "confirm-contact-approved");
        await sut.OnSubmittedAsync(item, s_user, ct);
        await sut.OnAssignmentChangedAsync(item, WorkItemAssignmentChange.Assigned, s_user, ct);

        Assert.Empty(_sent);
        Assert.Empty(_recorded);
    }

    [Theory]
    [InlineData("query-during-assessment")]
    [InlineData("resume-during-assessment")]
    [InlineData("make-determination")]
    public async Task Query_and_other_actions_send_nothing(string actionId)
    {
        await Apply(Item(), actionId);

        Assert.Empty(_sent);
        Assert.Empty(_recorded);
    }

    [Fact]
    public async Task A_sent_email_is_recorded_with_its_content()
    {
        await Apply(Item(), "duly-make");

        var recorded = Assert.Single(_recorded);
        Assert.Equal("notification-sent", recorded.Action);
        Assert.Equal("TonnageDulyMade", recorded.Details["templateKey"]);
        Assert.Equal("operator", recorded.Details["recipientRole"]);
        Assert.Equal("Subject", recorded.Details["emailSubject"]);
        Assert.Equal("Body", recorded.Details["emailBody"]);
    }

    [Fact]
    public void Every_tonnage_template_key_has_a_contract()
    {
        foreach (var key in TonnageNotificationTemplates.All)
        {
            Assert.True(NotifyTemplateContract.RequiredPlaceholders.ContainsKey(key), key);
            Assert.True(NotifyTemplateContract.AllowedPlaceholders.ContainsKey(key), key);
        }
    }

    public static TheoryData<string, string?> Events() =>
        new()
        {
            { "TonnageSubmitted", null },
            { "TonnageRegulatorSubmission", null },
            { "TonnageDulyMade", "duly-make" },
            { "TonnageSlaExtended", "sla-extend" },
            { "TonnageApproved", "confirm-contact-approved" },
            { "TonnageRefused", "confirm-contact-rejected" },
            { "TonnageOfficerAssignment", "assign" },
        };

    [Theory]
    [MemberData(nameof(Events))]
    public async Task Each_email_supplies_exactly_its_templates_placeholders(string templateKey, string? actionId)
    {
        var item = Item();
        item.SlaClock = new WorkItemSlaClock { StartedAt = item.SubmittedAt };
        item.AssignedToName = "Bob Officer";
        var sut = BuildSut();
        var ct = TestContext.Current.CancellationToken;

        if (actionId is null)
        {
            await sut.OnSubmittedAsync(item, s_user, ct);
        }
        else if (actionId == "assign")
        {
            await sut.OnAssignmentChangedAsync(item, WorkItemAssignmentChange.Assigned, s_user, ct);
        }
        else
        {
            await sut.OnActionAppliedAsync(item, actionId, "any", s_user, ct);
        }

        var sent = Assert.Single(_sent, s => s.TemplateKey == templateKey);
        var required = NotifyTemplateContract.RequiredPlaceholders[templateKey];
        var allowed = NotifyTemplateContract.AllowedPlaceholders[templateKey];
        Assert.All(required, k => Assert.Contains(k, sent.Personalisation.Keys));
        Assert.All(sent.Personalisation.Keys, k => Assert.Contains(k, allowed));
        foreach (var key in required)
        {
            Assert.False(string.IsNullOrEmpty(sent.Personalisation[key]), $"{templateKey}.{key} was empty");
        }
    }
}
