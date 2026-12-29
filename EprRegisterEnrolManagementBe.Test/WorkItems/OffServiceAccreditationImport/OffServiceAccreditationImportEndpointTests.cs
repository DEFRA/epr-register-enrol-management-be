using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.OffServiceAccreditationImport;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.OffServiceAccreditationImport;

/// <summary>
/// RA-930: the operator backend imports a 2027 accreditation that was approved off service
/// (<c>POST /work-items/re-accreditation/off-service-imports</c>). Case Management records it as a re-accreditation
/// work item that is already approved, holding the accreditation number and start date it was approved with. Nothing
/// is sent to the operator, nothing is pushed back to the operator backend, no number is minted, and a resend hands
/// back the first work item.
/// </summary>
public sealed class OffServiceAccreditationImportEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its app; each test gets the database a fresh app would. The two tests that replace the
    // import service (ConfigureTestServices) get a host of their own.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private const string Url = OffServiceAccreditationImportEndpoints.Route;
    private const string ApplicationId = "6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01";
    private const string AccreditationNumber = "A27ER5000270001PL";
    private const string StartDate = "2027-01-01";
    private const string Reason = "Approved off service before 1 January 2027";
    private const string Source = "RA-930 off-service import";

    private static Dictionary<string, object?> Payload(string applicationId = ApplicationId) =>
        new()
        {
            ["operatorApplicationId"] = applicationId,
            ["operatorOrganisationId"] = "65f0c0ffee0000000000aa01",
            ["organisationName"] = "Test Exporter Ltd",
            ["material"] = "Plastic",
            ["nation"] = "Wales",
            ["registrationNumber"] = "R26EX5000270001PL",
            // A submit would email this address, so its absence from the Notify fake means something.
            ["operatorEmail"] = "operator@example.com",
        };

    private static Dictionary<string, object?> Body(Dictionary<string, object?>? payload = null) =>
        new()
        {
            ["accreditationNumber"] = AccreditationNumber,
            ["accreditationStartDate"] = StartDate,
            ["reason"] = Reason,
            ["source"] = Source,
            ["payload"] = payload ?? Payload(),
        };

    private static Task<HttpResponseMessage> PostAsync(
        HttpClient client,
        object body,
        CancellationToken ct,
        string clientId = CallerAccessPolicies.BackendClientIdDefault
    )
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = JsonContent.Create(body) };
        request.Headers.Add(ClientIdDefaults.DefaultHeaderName, clientId);
        return client.SendAsync(request, ct);
    }

    private static async Task<(Guid Id, string Outcome)> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return (body.GetProperty("workItemId").GetGuid(), body.GetProperty("outcome").GetString()!);
    }

    private static Task<WorkItem?> FindImportedAsync(
        OverseasSiteAppFactory factory,
        CancellationToken ct,
        string applicationId = ApplicationId
    ) => factory.Persistence.FindBySubmissionKeyAsync(ReAccreditationType.Id, "operatorApplicationId", applicationId, ct);

    [Fact]
    public async Task An_off_service_accreditation_is_created_as_an_approved_re_accreditation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var response = await PostAsync(client, Body(), ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var (id, outcome) = await ReadAsync(response, ct);
        Assert.Equal(OffServiceAccreditationImportOutcomes.Created, outcome);
        var item = (await factory.Persistence.GetByIdAsync(id, ct))!;
        Assert.Equal(ReAccreditationType.Id, item.TypeId);
        Assert.Equal(ReAccreditationType.ApprovedStateId, item.StateId);
        Assert.Equal(CallerAccessPolicies.BackendClientIdDefault, item.SubmittedBy);
    }

    [Fact]
    public async Task The_imported_work_item_holds_the_accreditation_number_start_date_and_year_it_was_approved_with()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var (id, _) = await ReadAsync(await PostAsync(client, Body(), ct), ct);

        var payload = (await factory.Persistence.GetByIdAsync(id, ct))!.Payload;
        Assert.Equal(AccreditationNumber, payload[ReAccreditationAccreditationNumber.PayloadKey].AsString);
        Assert.Equal(StartDate, payload["accreditationStartDate"].AsString);
        Assert.Equal(2027, payload[AccreditationYear.Field].ToInt32());
        Assert.Equal("Wales", payload["nation"].AsString);
        Assert.Equal("Test Exporter Ltd", payload["organisationName"].AsString);
        Assert.False(string.IsNullOrWhiteSpace(payload["applicationReference"].AsString));
    }

    [Fact]
    public async Task A_nation_sent_in_any_case_is_stored_by_its_canonical_name()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var payload = Payload();
        payload["nation"] = "northernireland";

        var (id, _) = await ReadAsync(await PostAsync(client, Body(payload), ct), ct);

        Assert.Equal("NorthernIreland", (await factory.Persistence.GetByIdAsync(id, ct))!.Payload["nation"].AsString);
    }

    [Fact]
    public async Task The_payment_reference_says_the_accreditation_was_imported_off_service()
    {
        // No fee was taken through the service, so the reference is a fixed marker, never a made-up bank reference.
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var payload = Payload();
        payload["paymentReference"] = "PR/PK/REP/500027";

        var (id, _) = await ReadAsync(await PostAsync(client, Body(payload), ct), ct);

        var stored = (await factory.Persistence.GetByIdAsync(id, ct))!.Payload;
        Assert.Equal(OffServiceAccreditationImportService.PaymentReferenceMarker, stored["paymentReference"].AsString);
    }

    [Fact]
    public async Task The_history_starts_with_the_submission_and_records_the_import()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var (id, _) = await ReadAsync(await PostAsync(client, Body(), ct), ct);

        var item = (await factory.Persistence.GetByIdAsync(id, ct))!;
        Assert.Equal(["work-item-submitted", OffServiceAccreditationImportService.AuditAction], item.AuditLog.Select(a => a.Action));
        var entry = item.AuditLog[1];
        Assert.Equal("Imported: approved off service", entry.ActionDisplayName);
        Assert.Equal(ReAccreditationType.ApprovedStateId, entry.StateId);
        Assert.Equal("alice-1", entry.CreatedBy);
        Assert.Equal(Reason, entry.Details["reason"]);
        Assert.Equal(Source, entry.Details["source"]);
        Assert.Equal(AccreditationNumber, entry.Details[ReAccreditationAccreditationNumber.PayloadKey]);
        Assert.Equal(StartDate, entry.Details["accreditationStartDate"]);
    }

    [Fact]
    public async Task Importing_sends_no_email_pushes_nothing_back_and_mints_no_number()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var response = await PostAsync(client, Body(), ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Empty(factory.NotifyClient.ReceivedCalls());
        Assert.Empty(factory.PushAdapter.ReceivedCalls());
        Assert.Empty(factory.NumberAdapter.ReceivedCalls());
        // The submitted hooks record every email sent, skipped or failed, and the nation routing, in the history.
        var (id, _) = await ReadAsync(response, ct);
        var actions = (await factory.Persistence.GetByIdAsync(id, ct))!.AuditLog.Select(a => a.Action).ToList();
        Assert.DoesNotContain(actions, a => a.StartsWith("notification-", StringComparison.Ordinal));
        Assert.DoesNotContain("routed-to-nation", actions);
    }

    [Fact]
    public async Task Importing_the_same_application_again_hands_back_the_first_work_item()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var (firstId, _) = await ReadAsync(await PostAsync(client, Body(), ct), ct);
        var first = (await factory.Persistence.GetByIdAsync(firstId, ct))!;

        var response = await PostAsync(client, Body(), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (secondId, outcome) = await ReadAsync(response, ct);
        Assert.Equal(firstId, secondId);
        Assert.Equal(OffServiceAccreditationImportOutcomes.AlreadyImported, outcome);
        var item = (await factory.Persistence.GetByIdAsync(firstId, ct))!;
        Assert.Equal(first.Version, item.Version);
        Assert.Equal(first.AuditLog.Count, item.AuditLog.Count);
    }

    [Fact]
    public async Task Each_application_gets_its_own_work_item()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        const string otherApplicationId = "0b8d9a61-2f4e-4d1a-8c3b-7e6f5a4d3c02";
        var other = Body(Payload(otherApplicationId));
        other["accreditationNumber"] = "A27ER5000270002PL";

        var (firstId, _) = await ReadAsync(await PostAsync(client, Body(), ct), ct);
        var (secondId, outcome) = await ReadAsync(await PostAsync(client, other, ct), ct);

        Assert.NotEqual(firstId, secondId);
        Assert.Equal(OffServiceAccreditationImportOutcomes.Created, outcome);
        Assert.NotNull(await FindImportedAsync(factory, ct, otherApplicationId));
    }

    [Theory]
    [InlineData("frontend")]
    [InlineData("test-client")]
    public async Task Any_caller_but_the_operator_backend_is_forbidden(string clientId)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var response = await PostAsync(client, Body(), ct, clientId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(await FindImportedAsync(factory, ct));
    }

    [Fact]
    public async Task A_request_without_a_user_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove("x-cdp-user-id");
        client.DefaultRequestHeaders.Remove("x-cdp-user-name");

        var response = await PostAsync(client, Body(), ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(await FindImportedAsync(factory, ct));
    }

    /// <summary>A factory whose import service is <paramref name="service"/>, for the answers the real one rarely gives.</summary>
    private OverseasSiteAppFactory FactoryWith(IOffServiceAccreditationImportService service) =>
        new(fixture)
        {
            ConfigureTestServices = services =>
            {
                services.RemoveAll<IOffServiceAccreditationImportService>();
                services.AddSingleton(service);
            },
        };

    private static async Task<string?> ErrorCodeOfAsync(HttpResponseMessage response, CancellationToken ct) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("errorCode").GetString();

    [Fact]
    public async Task A_work_item_that_could_not_be_written_is_unprocessable()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = Substitute.For<IOffServiceAccreditationImportService>();
        service
            .ImportAsync(
                Arg.Any<ValidOffServiceAccreditationImport>(),
                Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new OffServiceAccreditationImportResult(null, "no unique reference"));
        await using var factory = FactoryWith(service);
        using var client = factory.CreateClient();

        var response = await PostAsync(client, Body(), ct);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(OffServiceAccreditationImportEndpoints.ImportFailedErrorCode, await ErrorCodeOfAsync(response, ct));
    }

    [Fact]
    public async Task A_payload_that_cannot_be_stored_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = Substitute.For<IOffServiceAccreditationImportService>();
        service
            .ImportAsync(
                Arg.Any<ValidOffServiceAccreditationImport>(),
                Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidWorkItemPayloadException("unsupported value"));
        await using var factory = FactoryWith(service);
        using var client = factory.CreateClient();

        var response = await PostAsync(client, Body(), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(OffServiceAccreditationImportEndpoints.PayloadInvalidErrorCode, await ErrorCodeOfAsync(response, ct));
    }

    private static Dictionary<string, object?> Without(string key)
    {
        var body = Body();
        body.Remove(key);
        return body;
    }

    private static Dictionary<string, object?> With(string key, object? value)
    {
        var body = Body();
        body[key] = value;
        return body;
    }

    private static Dictionary<string, object?> PayloadWithout(string key)
    {
        var payload = Payload();
        payload.Remove(key);
        return Body(payload);
    }

    private static Dictionary<string, object?> PayloadWith(string key, object? value)
    {
        var payload = Payload();
        payload[key] = value;
        return Body(payload);
    }

    public static TheoryData<string, string> InvalidBodies =>
        new()
        {
            { "null", "body-required" },
            { JsonSerializer.Serialize(Without("accreditationNumber")), "accreditation-number-required" },
            { JsonSerializer.Serialize(With("accreditationNumber", "  ")), "accreditation-number-required" },
            { JsonSerializer.Serialize(With("accreditationNumber", new string('A', 51))), "accreditation-number-required" },
            { JsonSerializer.Serialize(Without("accreditationStartDate")), "accreditation-start-date-invalid" },
            { JsonSerializer.Serialize(With("accreditationStartDate", "01/01/2027")), "accreditation-start-date-invalid" },
            { JsonSerializer.Serialize(With("accreditationStartDate", "2027-02-30")), "accreditation-start-date-invalid" },
            { JsonSerializer.Serialize(Without("reason")), "reason-required" },
            { JsonSerializer.Serialize(With("reason", new string('x', 501))), "reason-too-long" },
            { JsonSerializer.Serialize(Without("source")), "source-required" },
            { JsonSerializer.Serialize(Without("payload")), "payload-required" },
            { JsonSerializer.Serialize(With("payload", "not an object")), "payload-required" },
            { JsonSerializer.Serialize(PayloadWithout("operatorApplicationId")), "operator-application-id-required" },
            { JsonSerializer.Serialize(PayloadWithout("operatorOrganisationId")), "operator-organisation-id-required" },
            { JsonSerializer.Serialize(PayloadWithout("organisationName")), "organisation-name-required" },
            { JsonSerializer.Serialize(PayloadWithout("material")), "material-required" },
            { JsonSerializer.Serialize(PayloadWithout("nation")), "nation-invalid" },
            { JsonSerializer.Serialize(PayloadWith("nation", "Atlantis")), "nation-invalid" },
            { JsonSerializer.Serialize(PayloadWith("nation", "2")), "nation-invalid" },
        };

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task An_invalid_body_is_refused_and_nothing_is_written(string json, string errorCode)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, Url)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(ClientIdDefaults.DefaultHeaderName, CallerAccessPolicies.BackendClientIdDefault);
        var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(errorCode, problem.GetProperty("errorCode").GetString());
        Assert.Null(await FindImportedAsync(factory, ct));
    }
}
