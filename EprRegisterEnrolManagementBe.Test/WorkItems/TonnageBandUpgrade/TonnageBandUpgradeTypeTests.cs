using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.TonnageBandUpgrade;

public sealed class TonnageBandUpgradeTypeTests
{
    private static bool IsWithdraw(WorkItemTransition t) => t.ActionId.StartsWith("withdraw", StringComparison.Ordinal);

    // RA-497/RA-499: the tonnage band upgrade case type configuration. management-fe's
    // tonnage-band-upgrade filter maps to this exact type id.
    [Fact]
    public void Declares_its_case_type_configuration()
    {
        IWorkItemType type = new TonnageBandUpgradeType();

        Assert.Equal("upgrade-tonnage-band", type.TypeId);
        Assert.Equal("upgrade-tonnage-band", TonnageBandUpgradeType.Id);
        Assert.Equal("Upgrade tonnage", type.DisplayName);
        Assert.Equal(WorkItemCategories.InYearChange, type.Category);
        Assert.Equal("TON", type.InYearChangeCode);
        Assert.False(type.SplitsSubmissionPerSite);
        Assert.Contains(SubmissionPayload.PaymentReferenceField, type.RequiredSubmissionFields);
        Assert.Contains("nation", type.RequiredSubmissionFields);
        Assert.Contains("accreditationApplicationId", type.RequiredSubmissionFields);
        Assert.Contains("accreditationReference", type.RequiredSubmissionFields);
        Assert.Equal("v1", type.TemplateVersion);
        Assert.Equal("submitted", type.InitialState.Id);
    }

    // The standard lifecycle under its own id, with withdraw left to re-accreditation, as the ORS types.
    [Fact]
    public void Follows_the_standard_workflow_with_every_withdraw_transition_not_caller_invocable()
    {
        IWorkItemType type = new TonnageBandUpgradeType();

        Assert.Equal("standard-upgrade-tonnage-band", type.Workflow.Id);
        Assert.Same(StandardWorkflow.Definition.States, type.Workflow.States);
        var withdraws = type.Transitions.Where(IsWithdraw).ToList();
        Assert.Equal(7, withdraws.Count);
        Assert.All(withdraws, t => Assert.False(t.CallerInvocable));
        Assert.Equal(AddOverseasSiteType.WorkflowDefinition.Transitions, type.Transitions);
    }

    [Fact]
    public void Registers_alongside_the_other_types()
    {
        var registry = new WorkItemRegistry(
            [new ReAccreditationType(), new AddOverseasSiteType(), new UpdateOverseasSiteType(), new TonnageBandUpgradeType()]
        );

        Assert.NotNull(registry.Find("upgrade-tonnage-band"));
    }

    [Fact]
    public void A_full_payload_is_valid()
    {
        Assert.Null(Validate(Payload()));
    }

    public static TheoryData<string> RequiredFields =>
        new()
        {
            "operatorRequestId",
            "operatorOrganisationId",
            "organisationName",
            "material",
            "paymentReference",
            "nation",
            "accreditationApplicationId",
            "accreditationReference",
        };

    [Theory]
    [MemberData(nameof(RequiredFields))]
    public void A_payload_missing_a_required_field_is_refused(string field)
    {
        var payload = Payload();
        payload.Remove(field);

        var error = Validate(payload);

        Assert.Equal($"payload.{field} is required.", error?.Message);
        Assert.Null(error?.ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2026")]
    [InlineData(26)]
    public void A_payload_without_a_4_digit_accreditation_year_is_refused(object? year)
    {
        var payload = Payload();
        payload.Remove("accreditationYear");
        if (year is not null)
        {
            payload["accreditationYear"] = BsonValue.Create(year);
        }

        Assert.Equal("payload.accreditationYear must be a 4-digit year.", Validate(payload)?.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData("173800")]
    [InlineData(1.5)]
    public void A_payload_without_a_whole_non_negative_charge_is_refused(object? charge)
    {
        var payload = Payload();
        payload.Remove("chargePence");
        if (charge is not null)
        {
            payload["chargePence"] = BsonValue.Create(charge);
        }

        Assert.Equal("payload.chargePence must be a whole number of pence, 0 or more.", Validate(payload)?.Message);
    }

    [Fact]
    public void A_payload_without_a_tonnage_band_object_is_refused()
    {
        var payload = Payload();
        payload["tonnageBand"] = "UpTo5000";

        var error = Validate(payload);

        Assert.Equal("payload.tonnageBand must be an object with fromBand and toBand.", error?.Message);
        Assert.Equal(TonnageBandUpgradeType.InvalidTonnageBandErrorCode, error?.ErrorCode);
    }

    [Theory]
    [InlineData("fromBand", null)]
    [InlineData("fromBand", "Upto500")]
    [InlineData("toBand", "")]
    [InlineData("toBand", "Over20000")]
    [InlineData("toBand", "2")]
    public void A_band_that_is_not_a_planned_tonnage_band_name_is_refused(string field, string? value)
    {
        var payload = Payload();
        var band = payload["tonnageBand"].AsBsonDocument;
        band.Remove(field);
        if (value is not null)
        {
            band[field] = value;
        }

        var error = Validate(payload);

        Assert.Equal(
            $"payload.tonnageBand.{field} must be one of UpTo500, UpTo5000, UpTo10000, Over10000.",
            error?.Message
        );
        Assert.Equal(TonnageBandUpgradeType.InvalidTonnageBandErrorCode, error?.ErrorCode);
    }

    [Theory]
    [InlineData("UpTo5000", "UpTo5000")]
    [InlineData("UpTo5000", "UpTo500")]
    [InlineData("Over10000", "UpTo10000")]
    public void A_band_that_is_not_higher_is_refused(string fromBand, string toBand)
    {
        var error = Validate(Payload(fromBand, toBand));

        Assert.Equal("payload.tonnageBand.toBand must be higher than fromBand.", error?.Message);
        Assert.Equal(TonnageBandUpgradeType.InvalidTonnageBandErrorCode, error?.ErrorCode);
    }

    [Theory]
    [InlineData("UpTo500", "UpTo5000")]
    [InlineData("UpTo500", "Over10000")]
    [InlineData("UpTo5000", "UpTo10000")]
    [InlineData("UpTo10000", "Over10000")]
    public void Every_higher_band_is_accepted(string fromBand, string toBand)
    {
        Assert.Null(Validate(Payload(fromBand, toBand)));
    }

    private static SubmissionPayloadError? Validate(BsonDocument payload) =>
        ((IWorkItemType)new TonnageBandUpgradeType()).ValidateSubmissionPayload(payload);

    private static BsonDocument Payload(string fromBand = "UpTo500", string toBand = "UpTo5000") =>
        new()
        {
            ["operatorRequestId"] = "request-1",
            ["operatorOrganisationId"] = "org-1",
            ["organisationName"] = "Acme Recycling Ltd",
            ["material"] = "Plastic",
            ["accreditationYear"] = 2026,
            ["chargePence"] = 173_800,
            ["paymentReference"] = "PR/PK/REP/500500",
            ["nation"] = "England",
            ["accreditationApplicationId"] = "app-1",
            ["accreditationReference"] = "A26EX5005000001PL",
            ["tonnageBand"] = new BsonDocument { ["fromBand"] = fromBand, ["toBand"] = toBand },
        };
}
