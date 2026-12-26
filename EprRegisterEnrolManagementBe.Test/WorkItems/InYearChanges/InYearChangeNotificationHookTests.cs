using System.Security.Claims;
using EprRegisterEnrolManagementBe.Config;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.Test.Notifications;
using EprRegisterEnrolManagementBe.Test.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InYearChanges;

/// <summary>
/// RA-658: which email each in-year ORS change event sends, to whom, with
/// which placeholders, and what is recorded on the work item's history.
/// </summary>
public class InYearChangeNotificationHookTests
{
    private static readonly ClaimsPrincipal s_user = new(
        new ClaimsIdentity([new Claim("user:id", "user-1"), new Claim("user:name", "Alice")], "test")
    );

    private static readonly DateTimeOffset s_now = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed record Sent(string TemplateKey, string Recipient, Dictionary<string, string> Personalisation);

    private sealed record Recorded(Guid WorkItemId, string Action, Dictionary<string, string?> Details);

    private readonly INotifyClient _notifyClient = Substitute.For<INotifyClient>();
    private readonly IWorkItemAuditAppender _audit = Substitute.For<IWorkItemAuditAppender>();
    private readonly IWorkItemPersistence _persistence = Substitute.For<IWorkItemPersistence>();
    private readonly IRegulatorMailboxResolver _mailbox = Substitute.For<IRegulatorMailboxResolver>();
    private readonly List<Sent> _sent = [];
    private readonly List<Recorded> _recorded = [];

    public InYearChangeNotificationHookTests()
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
                _sent.Add(new Sent(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<Dictionary<string, string>>(2)));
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
                _recorded.Add(new Recorded(call.ArgAt<Guid>(0), call.ArgAt<string>(1), call.ArgAt<Dictionary<string, string?>>(3)));
                return true;
            });
        _mailbox.Resolve(Nation.England).Returns("england@example.test");
    }

    private InYearChangeNotificationHook BuildSut(NotifyConfig? config = null)
    {
        config ??= new NotifyConfig();
        config.RegulatorNames["England"] = "Environment Agency (EA)";
        foreach (var key in InYearNotificationTemplates.All)
        {
            config.Templates[key] = $"id-{key}";
        }

        // RA-948: the types whose name depends on the site's selected flag are
        // the real ones, so their own labels and defaults are what is checked.
        IWorkItemType[] realTypes = [new AddNewOverseasSiteType(), new UpdateOverseasSiteType()];
        var registry = Substitute.For<IWorkItemRegistry>();
        registry
            .Find(Arg.Any<string>())
            .Returns(call =>
            {
                var typeId = call.ArgAt<string>(0);
                if (realTypes.FirstOrDefault(t => t.TypeId == typeId) is { } real)
                {
                    return real;
                }

                var type = Substitute.For<IWorkItemType>();
                var display = $"Display {typeId}";
                type.DisplayName.Returns(display);
                type.ApprovedDisplayName.Returns(display);
                type.RegisteredDisplayName.Returns(display);
                return type;
            });
        var strategies = new StandardLifecycleStrategies(
            [.. new[] { AddOverseasSiteType.Id, AddNewOverseasSiteType.Id, UpdateOverseasSiteType.Id, WithdrawOverseasSiteType.Id }
                .Select(id =>
                {
                    var strategy = Substitute.For<IStandardLifecycleStrategy>();
                    strategy.Type.Returns(Substitute.For<IWorkItemType>());
                    strategy.Type.TypeId.Returns(id);
                    return strategy;
                })]
        );
        return new InYearChangeNotificationHook(
            new WorkItemNotificationSender(_notifyClient, _audit, config, NullLogger.Instance),
            _persistence,
            registry,
            new ServiceCollection().AddSingleton(strategies).BuildServiceProvider(),
            new InYearEmailSettings(
                _mailbox,
                Options.Create(config),
                Options.Create(new CaseManagementConfig { BaseUrl = "https://case-management.example.test/" }),
                Options.Create(new OperatorServiceConfig { BaseUrl = "https://operator.example.test" })
            ),
            NullLogger<InYearChangeNotificationHook>.Instance,
            new FakeTimeProvider(s_now)
        );
    }

    private static WorkItem Item(
        string typeId = "add-overseas-site",
        string reference = "IYC-ORS-1",
        string? submission = "SUB-1",
        string? email = "operator@example.com",
        string? fullName = "Olive Operator",
        string siteName = "Site One",
        Action<BsonDocument>? tweak = null
    )
    {
        var payload = new BsonDocument
        {
            ["organisationName"] = "Acme Ltd",
            ["registrationReference"] = "R25MA1234",
            ["accreditationReference"] = "A-2026-1",
            ["material"] = "Plastic",
            ["accreditationYear"] = 2026,
            ["nation"] = "England",
            ["applicationReference"] = reference,
            ["submittedBy"] = new BsonDocument { ["fullName"] = fullName ?? "", ["email"] = email ?? "" },
            ["site"] = new BsonDocument
            {
                ["siteId"] = "s-1",
                ["orsId"] = "ORS-9",
                ["siteName"] = siteName,
                ["siteAddress"] = new BsonDocument { ["line1"] = "1 Road", ["town"] = "Pune" },
                ["country"] = "India",
            },
            ["effectiveDate"] = "2026-05-01",
        };
        if (submission is not null)
        {
            payload["submissionReference"] = submission;
        }

        tweak?.Invoke(payload);
        return new WorkItem
        {
            TypeId = typeId,
            StateId = "submitted",
            Payload = payload,
            SubmittedAt = new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc),
        };
    }

    private Task Apply(WorkItem item, string actionId, string fromState = "any") =>
        BuildSut().OnActionAppliedAsync(item, actionId, fromState, s_user, TestContext.Current.CancellationToken);

    private static Task Apply(InYearChangeNotificationHook sut, WorkItem item, string actionId, string fromState = "any") =>
        sut.OnActionAppliedAsync(item, actionId, fromState, s_user, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("duly-make", "InYearDulyMade")]
    [InlineData("confirm-contact-approved", "InYearApproved")]
    [InlineData("confirm-contact-rejected", "InYearRefused")]
    public async Task An_operator_event_emails_the_submitter_only(string actionId, string templateKey)
    {
        await Apply(Item(), actionId);

        var sent = Assert.Single(_sent);
        Assert.Equal(templateKey, sent.TemplateKey);
        Assert.Equal("operator@example.com", sent.Recipient);
        Assert.Equal("Olive Operator", sent.Personalisation["contactName"]);
        Assert.Equal("IYC-ORS-1", sent.Personalisation["reference"]);
        Assert.Equal("R25MA1234", sent.Personalisation["registration_number"]);
        Assert.Equal("A-2026-1", sent.Personalisation["accreditation_number"]);
    }

    [Fact]
    public async Task A_blank_submitter_name_falls_back_to_the_organisation_name()
    {
        await Apply(Item(fullName: ""), "duly-make");

        Assert.Equal("Acme Ltd", Assert.Single(_sent).Personalisation["contactName"]);
    }

    [Fact]
    public async Task Duly_made_carries_the_submission_date_and_the_site()
    {
        await Apply(Item(), "duly-make");

        var p = Assert.Single(_sent).Personalisation;
        Assert.Equal("1 February 2026", p["submission_date"]);
        Assert.Equal("Site One", p["site_name"]);
        Assert.Equal("Display add-overseas-site", p["application_type"]);
        Assert.Equal("2026", p["year"]);
        Assert.Equal("Environment Agency (EA)", p["regulator_name"]);
        Assert.Equal("england@example.test", p["regulator_email"]);
    }

    // RA-948: a new or updated ORS is named "approved" or "registered" from its
    // site's selected flag, as case management labels it. A missing flag reads as
    // the type's own default when the item was saved: registered for a new ORS,
    // approved for an update.
    [Theory]
    [InlineData("add-new-overseas-site", true, "New approved ORS")]
    [InlineData("add-new-overseas-site", false, "New registered ORS")]
    [InlineData("add-new-overseas-site", null, "New registered ORS")]
    [InlineData("update-overseas-site", true, "Update approved ORS")]
    [InlineData("update-overseas-site", false, "Update registered ORS")]
    [InlineData("update-overseas-site", null, "Update approved ORS")]
    [InlineData("add-overseas-site", true, "Display add-overseas-site")]
    [InlineData("add-overseas-site", false, "Display add-overseas-site")]
    [InlineData("withdraw-overseas-site", true, "Display withdraw-overseas-site")]
    [InlineData("withdraw-overseas-site", false, "Display withdraw-overseas-site")]
    public async Task The_application_type_names_a_new_or_updated_ors_approved_or_registered(
        string typeId,
        bool? selected,
        string expected
    )
    {
        await Apply(Item(typeId, tweak: p => WithSiteSelected(p, selected)), "duly-make");

        Assert.Equal(expected, Assert.Single(_sent).Personalisation["application_type"]);
    }

    private static void WithSiteSelected(BsonDocument payload, bool? selected)
    {
        if (selected is { } value)
        {
            payload["site"]["selected"] = value;
        }
    }

    // RA-884: duly made whilst a query is open is a queried -> queried self-loop
    // with its own action id. The operator gets the same email as a duly make.
    [Theory]
    [InlineData("add-overseas-site", "Display add-overseas-site")]
    [InlineData("add-new-overseas-site", "New registered ORS")]
    [InlineData("update-overseas-site", "Update approved ORS")]
    [InlineData("withdraw-overseas-site", "Display withdraw-overseas-site")]
    public async Task Duly_made_whilst_queried_sends_the_duly_made_email(string typeId, string applicationType)
    {
        var item = Item(typeId);
        item.StateId = "queried";

        await Apply(item, "duly-make-during-query", fromState: "queried");

        var sent = Assert.Single(_sent);
        Assert.Equal("InYearDulyMade", sent.TemplateKey);
        Assert.Equal("operator@example.com", sent.Recipient);
        Assert.Equal("Olive Operator", sent.Personalisation["contactName"]);
        Assert.Equal("IYC-ORS-1", sent.Personalisation["reference"]);
        Assert.Equal("1 February 2026", sent.Personalisation["submission_date"]);
        Assert.Equal("Site One", sent.Personalisation["site_name"]);
        Assert.Equal(applicationType, sent.Personalisation["application_type"]);
        Assert.Equal("Environment Agency (EA)", sent.Personalisation["regulator_name"]);
        Assert.Equal("england@example.test", sent.Personalisation["regulator_email"]);
        var recorded = Assert.Single(_recorded);
        Assert.Equal("notification-sent", recorded.Action);
        Assert.Equal("duly-make-during-query", recorded.Details["lifecycleEvent"]);
    }

    [Theory]
    [InlineData("add-overseas-site")]
    [InlineData("add-new-overseas-site")]
    [InlineData("update-overseas-site")]
    public async Task Approving_an_added_new_or_updated_ors_sends_the_approval_with_its_validity(string typeId)
    {
        await Apply(Item(typeId), "confirm-contact-approved");

        var sent = Assert.Single(_sent);
        Assert.Equal("InYearApproved", sent.TemplateKey);
        Assert.Equal("1 May 2026", sent.Personalisation["valid_from"]);
        Assert.Equal("31 December 2026", sent.Personalisation["valid_to"]);
        Assert.Equal("10 March 2026", sent.Personalisation["decision_date"]);
        Assert.Equal("ORS-9", sent.Personalisation["site_id"]);
        Assert.Equal("India", sent.Personalisation["country"]);
        Assert.Equal("https://operator.example.test", sent.Personalisation["portal_link"]);
    }

    [Fact]
    public async Task Approving_a_withdrawal_sends_withdrawn_with_the_last_day_and_not_the_approval()
    {
        await Apply(Item("withdraw-overseas-site"), "confirm-contact-approved");

        var sent = Assert.Single(_sent);
        Assert.Equal("InYearWithdrawn", sent.TemplateKey);
        Assert.Equal("1 May 2026", sent.Personalisation["valid_to"]);
        Assert.Equal("england@example.test", sent.Personalisation["regulator_email"]);
        Assert.Equal("Environment Agency (EA)", sent.Personalisation["regulator_name"]);
        Assert.False(sent.Personalisation.ContainsKey("valid_from"));
        Assert.DoesNotContain(_sent, s => s.TemplateKey == "InYearApproved");
    }

    [Fact]
    public async Task Refusing_a_withdrawal_sends_the_refusal()
    {
        await Apply(Item("withdraw-overseas-site"), "confirm-contact-rejected");

        Assert.Equal("InYearRefused", Assert.Single(_sent).TemplateKey);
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
        Assert.Equal("InYearSlaExtended", sent.TemplateKey);
        Assert.Equal("12 May 2026", sent.Personalisation["sla_deadline"]);
    }

    [Fact]
    public async Task Extending_the_sla_without_a_clock_records_a_failure_and_sends_nothing()
    {
        await Apply(Item(), "sla-extend");

        Assert.Empty(_sent);
        Assert.Equal("notification-failed", Assert.Single(_recorded).Action);
    }

    [Fact]
    public async Task A_query_emails_the_operator_with_the_date_it_was_raised()
    {
        var item = Item(tweak: p => p["currentQuery"] = FreshQueryTestData.CurrentQuery());
        const string actionId = "query-during-assessment";
        FreshQueryTestData.AppendQueryTransition(item, actionId, FreshQueryTestData.FromStateFor(actionId));

        await Apply(item, actionId, FreshQueryTestData.FromStateFor(actionId));

        var sent = Assert.Single(_sent);
        Assert.Equal("InYearQueried", sent.TemplateKey);
        Assert.Equal("3 November 2025", sent.Personalisation["queried_date"]);
    }

    [Fact]
    public async Task A_query_with_no_current_query_records_a_failure_and_sends_nothing()
    {
        await Apply(Item(), "query-during-assessment");

        Assert.Empty(_sent);
        var recorded = Assert.Single(_recorded);
        Assert.Equal("notification-failed", recorded.Action);
        Assert.Contains("currentQuery", recorded.Details["reason"]);
    }

    [Fact]
    public async Task The_operators_response_to_a_query_emails_the_regulator_only()
    {
        await Apply(Item(), "resume-during-assessment");

        var sent = Assert.Single(_sent);
        Assert.Equal("InYearQueryResponse", sent.TemplateKey);
        Assert.Equal("england@example.test", sent.Recipient);
        Assert.StartsWith("https://case-management.example.test/work-items/", sent.Personalisation["work_item_link"]);
    }

    [Theory]
    [InlineData(WorkItemAssignmentChange.Assigned, "has been assigned to Bob Officer")]
    [InlineData(WorkItemAssignmentChange.Reassigned, "has been reassigned to Bob Officer")]
    [InlineData(WorkItemAssignmentChange.Unassigned, "has been unassigned")]
    public async Task An_assignment_change_emails_the_regulator_only(WorkItemAssignmentChange change, string expected)
    {
        var item = Item();
        item.AssignedToName = change == WorkItemAssignmentChange.Unassigned ? null : "Bob Officer";

        await BuildSut().OnAssignmentChangedAsync(item, change, s_user, TestContext.Current.CancellationToken);

        var sent = Assert.Single(_sent);
        Assert.Equal("InYearOfficerAssignment", sent.TemplateKey);
        Assert.Equal("england@example.test", sent.Recipient);
        Assert.Equal(expected, sent.Personalisation["assignment_event"]);
        Assert.Equal("Alice", sent.Personalisation["changed_by"]);
    }

    [Fact]
    public async Task A_regulator_email_without_a_mailbox_is_recorded_as_skipped()
    {
        _mailbox.Resolve(Nation.England).Returns((string?)null);

        await Apply(Item(), "resume-during-assessment");

        Assert.Empty(_sent);
        var recorded = Assert.Single(_recorded);
        Assert.Equal("notification-skipped", recorded.Action);
        Assert.Equal("missing-regulator-mailbox", recorded.Details["reason"]);
    }

    [Fact]
    public async Task An_operator_email_without_an_address_is_recorded_as_skipped()
    {
        await Apply(Item(email: ""), "duly-make");

        Assert.Empty(_sent);
        Assert.Equal("missing-operator-email", Assert.Single(_recorded).Details["reason"]);
    }

    [Fact]
    public async Task A_blank_application_reference_records_a_failure_and_sends_nothing()
    {
        await Apply(Item(reference: ""), "duly-make");

        Assert.Empty(_sent);
        Assert.Equal("notification-failed", Assert.Single(_recorded).Action);
    }

    [Fact]
    public async Task A_disabled_trigger_skips_only_that_email()
    {
        var config = new NotifyConfig { TriggersEnabled = { ["InYearDulyMade"] = false } };
        var sut = BuildSut(config);

        await Apply(sut, Item(), "duly-make");
        await Apply(sut, Item(), "confirm-contact-rejected");

        Assert.Equal("InYearRefused", Assert.Single(_sent).TemplateKey);
        Assert.Contains(_recorded, r => r.Action == "notification-skipped" && r.Details["reason"] == "trigger-disabled");
    }

    [Theory]
    [InlineData("upgrade-tonnage-band")]
    [InlineData("re-accreditation")]
    public async Task Other_work_item_types_send_nothing(string typeId)
    {
        var sut = BuildSut();
        var item = Item(typeId);

        await Apply(sut, item, "duly-make");
        // RA-884: re-accreditation's hook sends its own DulyMade for this action.
        await Apply(sut, item, "duly-make-during-query", fromState: "queried");
        await sut.OnSubmittedAsync(item, s_user, TestContext.Current.CancellationToken);
        await sut.OnAssignmentChangedAsync(item, WorkItemAssignmentChange.Assigned, s_user, TestContext.Current.CancellationToken);

        Assert.Empty(_sent);
        Assert.Empty(_recorded);
    }

    [Fact]
    public async Task An_unmapped_action_sends_nothing()
    {
        await Apply(Item(), "make-determination");

        Assert.Empty(_sent);
        Assert.Empty(_recorded);
    }

    [Fact]
    public async Task A_sent_email_is_recorded_with_its_content()
    {
        await Apply(Item(), "duly-make");

        var recorded = Assert.Single(_recorded);
        Assert.Equal("notification-sent", recorded.Action);
        Assert.Equal("InYearDulyMade", recorded.Details["templateKey"]);
        Assert.Equal("operator", recorded.Details["recipientRole"]);
        Assert.Equal("Subject", recorded.Details["emailSubject"]);
        Assert.Equal("Body", recorded.Details["emailBody"]);
    }

    [Fact]
    public async Task A_three_site_submission_sends_each_email_once_and_records_it_on_every_item()
    {
        var first = Item("add-overseas-site", "IYC-ORS-1", siteName: "Site One");
        var second = Item("add-new-overseas-site", "IYC-ORS-2", siteName: "Site Two");
        var third = Item("add-overseas-site", "IYC-ORS-3", siteName: "");
        _persistence
            .FindBySubmissionReferenceAsync("SUB-1", Arg.Any<CancellationToken>())
            .Returns(new List<WorkItem> { first, second, third });
        var sut = BuildSut();

        foreach (var item in new[] { first, second, third })
        {
            await sut.OnSubmittedAsync(item, s_user, TestContext.Current.CancellationToken);
        }

        Assert.Equal(2, _sent.Count);
        var operatorEmail = _sent.Single(s => s.TemplateKey == "InYearSubmitted");
        Assert.Equal("SUB-1", operatorEmail.Personalisation["reference"]);
        Assert.Equal("Display add-overseas-site, New registered ORS", operatorEmail.Personalisation["application_type"]);
        var lines = operatorEmail.Personalisation["site_details"].Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("* IYC-ORS-1 (Display add-overseas-site): ORS ORS-9, Site One, 1 Road, Pune, India", lines[0]);
        Assert.Equal("* IYC-ORS-3 (Display add-overseas-site): ORS ORS-9, 1 Road, Pune, India", lines[2]);
        Assert.Equal("england@example.test", _sent.Single(s => s.TemplateKey == "InYearRegulatorSubmission").Recipient);

        foreach (var item in new[] { first, second, third })
        {
            Assert.Equal(2, _recorded.Count(r => r.WorkItemId == item.Id && r.Action == "notification-sent"));
        }
    }

    [Fact]
    public async Task A_submission_whose_lookup_finds_nothing_sends_for_the_item_itself()
    {
        _persistence
            .FindBySubmissionReferenceAsync("SUB-1", Arg.Any<CancellationToken>())
            .Returns(new List<WorkItem>());
        var item = Item();

        await BuildSut().OnSubmittedAsync(item, s_user, TestContext.Current.CancellationToken);

        Assert.Equal(2, _sent.Count);
        Assert.All(_recorded, r => Assert.Equal(item.Id, r.WorkItemId));
    }

    [Fact]
    public void Every_in_year_template_key_has_a_contract()
    {
        foreach (var key in InYearNotificationTemplates.All)
        {
            Assert.True(NotifyTemplateContract.RequiredPlaceholders.ContainsKey(key), key);
        }
    }

    public static TheoryData<string, string?> Events() =>
        new()
        {
            { "InYearDulyMade", "duly-make" },
            { "InYearApproved", "confirm-contact-approved" },
            { "InYearWithdrawn", "confirm-contact-approved" },
            { "InYearRefused", "confirm-contact-rejected" },
            { "InYearSlaExtended", "sla-extend" },
            { "InYearQueryResponse", "resume-during-assessment" },
            { "InYearQueried", "query-during-assessment" },
            { "InYearSubmitted", null },
            { "InYearRegulatorSubmission", null },
            { "InYearOfficerAssignment", "assign" },
        };

    [Theory]
    [MemberData(nameof(Events))]
    public async Task Each_email_supplies_exactly_its_templates_placeholders(string templateKey, string? actionId)
    {
        // Only a withdraw-ORS item's approval sends the Withdrawn email.
        var typeId = templateKey == "InYearWithdrawn" ? "withdraw-overseas-site" : "add-overseas-site";
        var item = Item(typeId, tweak: p => p["currentQuery"] = FreshQueryTestData.CurrentQuery());
        item.SlaClock = new WorkItemSlaClock { StartedAt = item.SubmittedAt };
        item.AssignedToName = "Bob Officer";

        await Raise(item, actionId);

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

    public static TheoryData<string, string?> EmailsWithSiteDetails() =>
        new() { { "InYearSubmitted", null }, { "InYearRegulatorSubmission", null } };

    public static TheoryData<string, string?> EmailsWithoutSiteDetails() =>
        new()
        {
            { "InYearQueried", "query-during-assessment" },
            { "InYearDulyMade", "duly-make" },
            { "InYearApproved", "confirm-contact-approved" },
            { "InYearRefused", "confirm-contact-rejected" },
            { "InYearOfficerAssignment", "assign" },
        };

    // RA-948: every email that names the change type names an updated registered
    // ORS as such, and the submission emails' site list does too.
    [Theory]
    [MemberData(nameof(EmailsWithSiteDetails))]
    public async Task Each_email_with_site_details_names_an_updated_registered_ors_as_such(
        string templateKey,
        string? actionId
    )
    {
        var sent = await SendForUpdatedRegisteredOrs(templateKey, actionId);

        Assert.Equal("Update registered ORS", sent.Personalisation["application_type"]);
        Assert.StartsWith("* IYC-ORS-1 (Update registered ORS): ", sent.Personalisation["site_details"], StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(EmailsWithoutSiteDetails))]
    public async Task Each_email_without_site_details_names_an_updated_registered_ors_as_such(
        string templateKey,
        string? actionId
    )
    {
        var sent = await SendForUpdatedRegisteredOrs(templateKey, actionId);

        Assert.Equal("Update registered ORS", sent.Personalisation["application_type"]);
        Assert.False(sent.Personalisation.ContainsKey("site_details"));
    }

    /// <summary>Raises <paramref name="actionId"/> on an update-registered-ORS item and returns the one <paramref name="templateKey"/> email sent.</summary>
    private async Task<Sent> SendForUpdatedRegisteredOrs(string templateKey, string? actionId)
    {
        var item = Item(
            "update-overseas-site",
            tweak: p =>
            {
                p["site"]["selected"] = false;
                p["currentQuery"] = FreshQueryTestData.CurrentQuery();
            }
        );
        item.AssignedToName = "Bob Officer";

        await Raise(item, actionId);

        return Assert.Single(_sent, s => s.TemplateKey == templateKey);
    }

    /// <summary>Raises the hook event behind <paramref name="actionId"/>: null is the submission, "assign" an assignment.</summary>
    private async Task Raise(WorkItem item, string? actionId)
    {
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
        else if (actionId.StartsWith("query-during-", StringComparison.Ordinal))
        {
            FreshQueryTestData.AppendQueryTransition(item, actionId, FreshQueryTestData.FromStateFor(actionId));
            await sut.OnActionAppliedAsync(item, actionId, FreshQueryTestData.FromStateFor(actionId), s_user, ct);
        }
        else
        {
            await sut.OnActionAppliedAsync(item, actionId, "any", s_user, ct);
        }
    }
}
