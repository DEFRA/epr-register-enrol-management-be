using System.Security.Claims;
using System.Text.Json;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.OffServiceAccreditationImport;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.OffServiceAccreditationImport;

/// <summary>
/// RA-930: how <see cref="OffServiceAccreditationImportService"/> hands a validated import to the engine and reads its
/// answer. The end-to-end behaviour (state, history, no email, replay) is in the endpoint tests.
/// </summary>
public sealed class OffServiceAccreditationImportServiceTests
{
    private readonly IWorkItemService _engine = Substitute.For<IWorkItemService>();

    private OffServiceAccreditationImportService Service(params IWorkItemType[] types) =>
        new(
            new WorkItemRegistry(types.Length > 0 ? types : [new ReAccreditationType()]),
            _engine,
            NullLogger<OffServiceAccreditationImportService>.Instance
        );

    // As the validator hands it over: parsed values, with the payload's own nation still in the raw casing.
    private static ValidOffServiceAccreditationImport Request() =>
        new(
            "A27ER5000270001PL",
            new DateOnly(2027, 1, 1),
            Nation.NorthernIreland,
            "Approved off service",
            "RA-930 off-service import",
            JsonSerializer.SerializeToElement(
                new
                {
                    operatorApplicationId = "app-1",
                    operatorOrganisationId = "org-1",
                    organisationName = "Test Exporter Ltd",
                    material = "Plastic",
                    nation = "northernireland",
                }
            )
        );

    private static ClaimsPrincipal User(params Claim[] claims) =>
        new(new ClaimsIdentity([new Claim("user:id", "alice-1"), .. claims], "test"));

    private WorkItemSubmissionRequest CapturedSubmission() =>
        (WorkItemSubmissionRequest)_engine.ReceivedCalls().Single().GetArguments()[0]!;

    private void EngineAnswers(WorkItemActionResult result) =>
        _engine
            .ImportAsync(Arg.Any<WorkItemSubmissionRequest>(), Arg.Any<WorkItemImport>(), Arg.Any<CancellationToken>())
            .Returns(result);

    private static WorkItem Item(BsonDocument? payload = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            TypeId = ReAccreditationType.Id,
            StateId = ReAccreditationType.ApprovedStateId,
            Payload = payload ?? new BsonDocument { ["applicationReference"] = "AP-1" },
        };

    [Fact]
    public async Task The_parsed_nation_replaces_the_payload_s_own_spelling()
    {
        EngineAnswers(WorkItemActionResult.Success(Item()));

        await Service().ImportAsync(Request(), User(), TestContext.Current.CancellationToken);

        Assert.Equal("NorthernIreland", CapturedSubmission().Payload["nation"].AsString);
    }

    [Fact]
    public async Task The_work_item_is_imported_as_approved_with_the_import_audit_entry()
    {
        EngineAnswers(WorkItemActionResult.Success(Item()));

        await Service().ImportAsync(Request(), User(), TestContext.Current.CancellationToken);

        var import = (WorkItemImport)_engine.ReceivedCalls().Single().GetArguments()[1]!;
        Assert.Equal(ReAccreditationType.ApprovedStateId, import.StateId);
        Assert.Equal(OffServiceAccreditationImportService.AuditAction, import.AuditAction);
        Assert.Equal("2027", import.AuditDetails[AccreditationYear.Field]);
    }

    [Fact]
    public async Task The_submitter_is_the_calling_client()
    {
        EngineAnswers(WorkItemActionResult.Success(Item()));

        await Service()
            .ImportAsync(Request(), User(new Claim("client_id", "epr-register-enrol-backend")), TestContext.Current.CancellationToken);

        Assert.Equal("epr-register-enrol-backend", CapturedSubmission().SubmittedBy);
    }

    [Fact]
    public async Task Without_a_client_id_the_submitter_is_the_name_identifier()
    {
        EngineAnswers(WorkItemActionResult.Success(Item()));

        await Service()
            .ImportAsync(Request(), User(new Claim(ClaimTypes.NameIdentifier, "backend-name")), TestContext.Current.CancellationToken);

        Assert.Equal("backend-name", CapturedSubmission().SubmittedBy);
    }

    [Fact]
    public async Task A_work_item_the_engine_could_not_write_is_reported_with_the_engine_s_reason()
    {
        EngineAnswers(
            WorkItemActionResult.Failure(WorkItemActionFailureCode.ApplicationReferenceExhausted, "no unique reference")
        );

        var result = await Service().ImportAsync(Request(), User(), TestContext.Current.CancellationToken);

        Assert.Null(result.Response);
        Assert.Equal("no unique reference", result.FailureDetail);
    }

    [Fact]
    public async Task A_replay_is_reported_as_already_imported()
    {
        var item = Item();
        EngineAnswers(WorkItemActionResult.IdempotentReplay(item));

        var result = await Service().ImportAsync(Request(), User(), TestContext.Current.CancellationToken);

        Assert.Equal(new OffServiceAccreditationImportResponse(item.Id, "AP-1", OffServiceAccreditationImportOutcomes.AlreadyImported), result.Response);
    }

    [Fact]
    public async Task A_work_item_without_an_application_reference_is_answered_with_an_empty_one()
    {
        EngineAnswers(WorkItemActionResult.Success(Item(new BsonDocument())));

        var result = await Service().ImportAsync(Request(), User(), TestContext.Current.CancellationToken);

        Assert.Equal(string.Empty, result.Response!.ApplicationReference);
    }

    [Fact]
    public async Task Without_the_re_accreditation_type_registered_the_import_throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(new AddOverseasSiteType()).ImportAsync(Request(), User(), TestContext.Current.CancellationToken)
        );
        Assert.Empty(_engine.ReceivedCalls());
    }
}
