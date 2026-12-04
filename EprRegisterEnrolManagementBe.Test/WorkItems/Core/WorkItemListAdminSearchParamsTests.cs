using System.Net;
using System.Net.Http.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Test.Auth;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-751: the <c>q</c>, <c>assigned</c> and <c>archived</c> parameters of
/// <c>GET /work-items</c>. <c>assigned</c> and <c>archived</c> are optional,
/// but when sent they must be exactly <c>true</c> or <c>false</c>: anything
/// else is a 400 ValidationProblem and an Error log, never a silently dropped
/// filter.
/// </summary>
public class WorkItemListAdminSearchParamsTests
{
    private static QueryCollection Query(params (string Key, string[] Values)[] pairs) =>
        new(pairs.ToDictionary(p => p.Key, p => new StringValues(p.Values)));

    [Fact]
    public void Binds_q_assigned_and_archived()
    {
        var query = WorkItemQueryBinding.FromQueryString(
            Query(("q", ["  RA-900000751 "]), ("assigned", ["TRUE"]), ("archived", ["false"]))
        );

        Assert.Equal("RA-900000751", query.NormalisedQ);
        Assert.True(query.Assigned);
        Assert.False(query.Archived);
    }

    [Fact]
    public void Absent_params_bind_to_no_filter()
    {
        var query = WorkItemQueryBinding.FromQueryString(Query());

        Assert.Null(query.NormalisedQ);
        Assert.Null(query.Assigned);
        Assert.Null(query.Archived);
        Assert.Empty(WorkItemQueryBinding.Validate(Query()));
    }

    [Fact]
    public void Blank_q_is_no_filter()
    {
        Assert.Null(WorkItemQueryBinding.FromQueryString(Query(("q", ["   "]))).NormalisedQ);
    }

    [Theory]
    [InlineData("assigned", "yes")]
    [InlineData("assigned", "1")]
    [InlineData("assigned", "")]
    [InlineData("archived", "on")]
    [InlineData("archived", "maybe")]
    [InlineData("archived", "")]
    public void Validate_rejects_anything_but_true_or_false(string key, string value)
    {
        var errors = WorkItemQueryBinding.Validate(Query((key, [value])));

        Assert.Equal([$"'{key}' must be 'true' or 'false'."], errors[key]);
    }

    [Theory]
    [InlineData("last-modified")]
    [InlineData("  Due-Date ")]
    [InlineData("organisation")]
    [InlineData("status")]
    [InlineData("")]
    public void Validate_accepts_every_known_sort_token_and_a_blank_one(string token)
    {
        Assert.Empty(WorkItemQueryBinding.Validate(Query(("sort", [token]))));
    }

    [Theory]
    [InlineData("last-modifed")]
    [InlineData("submittedAt")]
    [InlineData("newest")]
    public void Validate_rejects_an_unknown_sort_token(string token)
    {
        var errors = WorkItemQueryBinding.Validate(Query(("sort", [token])));

        Assert.Equal(
            ["'sort' must be one of: due-date, last-modified, organisation, status."],
            errors["sort"]
        );
    }

    [Theory]
    [InlineData("asc")]
    [InlineData("DESC")]
    [InlineData("ascending")]
    [InlineData("descending")]
    [InlineData(" ")]
    public void Validate_accepts_every_known_direction_and_a_blank_one(string dir)
    {
        Assert.Empty(WorkItemQueryBinding.Validate(Query(("dir", [dir]))));
    }

    [Theory]
    [InlineData("down")]
    [InlineData("newest")]
    [InlineData("-1")]
    public void Validate_rejects_an_unknown_direction(string dir)
    {
        var errors = WorkItemQueryBinding.Validate(Query(("dir", [dir])));

        Assert.Equal(["'dir' must be 'asc' or 'desc'."], errors["dir"]);
    }

    [Fact]
    public void Validate_accepts_a_q_of_100_characters_after_trimming()
    {
        Assert.Empty(WorkItemQueryBinding.Validate(Query(("q", ["  " + new string('a', 100) + "  "]))));
    }

    [Fact]
    public void Validate_rejects_a_q_longer_than_100_characters()
    {
        var errors = WorkItemQueryBinding.Validate(Query(("q", [new string('a', 101)])));

        Assert.Equal(["'q' must be 100 characters or fewer."], errors["q"]);
    }

    [Fact]
    public void Validate_rejects_a_repeated_q()
    {
        var errors = WorkItemQueryBinding.Validate(Query(("q", ["a", "b"])));

        Assert.Equal(["'q' must be sent once."], errors["q"]);
    }

    [Theory]
    [InlineData("sort", "", "status")]
    [InlineData("sort", "status", "status")]
    [InlineData("dir", "asc", "desc")]
    public void Validate_rejects_a_repeated_sort_or_dir(string key, string first, string second)
    {
        // Binding reads only the first value, so ?sort=&sort=status would
        // otherwise validate and then sort by nothing.
        var errors = WorkItemQueryBinding.Validate(Query((key, [first, second])));

        Assert.Equal([$"'{key}' must be sent once."], errors[key]);
    }

    [Fact]
    public void Validate_rejects_a_repeated_assigned()
    {
        var errors = WorkItemQueryBinding.Validate(Query(("assigned", ["true", "false"])));

        Assert.True(errors.ContainsKey("assigned"));
    }

    [Theory]
    [InlineData("unassigned", "true")]
    [InlineData("assigneeId", "alice")]
    public void Validate_rejects_assigned_combined_with_the_older_assignee_filters(string key, string value)
    {
        var errors = WorkItemQueryBinding.Validate(Query(("assigned", ["true"]), (key, [value])));

        Assert.Equal(
            ["'assigned' cannot be combined with 'unassigned' or 'assigneeId'."],
            errors["assigned"]
        );
    }

    // RA-755: the Linked records panels' exact-id filters. Each is bound and
    // validated the same way, so each test runs for all three.
    public static TheoryData<string> ExactIdParams =>
        new() { "accreditationNumber", "registrationNumber", "operatorOrganisationId" };

    private static string? Normalised(WorkItemQuery query, string key) =>
        key switch
        {
            "accreditationNumber" => query.NormalisedAccreditationNumber,
            "registrationNumber" => query.NormalisedRegistrationNumber,
            "operatorOrganisationId" => query.NormalisedOperatorOrganisationId,
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
        };

    [Theory]
    [MemberData(nameof(ExactIdParams))]
    public void Binds_an_exact_id_trimmed_and_otherwise_unchanged(string key)
    {
        var query = Query((key, ["  A27ER9006910246PL "]));

        Assert.Equal("A27ER9006910246PL", Normalised(WorkItemQueryBinding.FromQueryString(query), key));
        Assert.Empty(WorkItemQueryBinding.Validate(query));
    }

    [Theory]
    [MemberData(nameof(ExactIdParams))]
    public void Absent_exact_id_is_no_filter(string key)
    {
        Assert.Null(Normalised(WorkItemQueryBinding.FromQueryString(Query()), key));
    }

    [Fact]
    public void Binds_all_three_exact_ids_together()
    {
        var query = WorkItemQueryBinding.FromQueryString(
            Query(
                ("accreditationNumber", ["A27ER9006910246PL"]),
                ("registrationNumber", ["R25ER9006910001PL"]),
                ("operatorOrganisationId", ["0b2c1d6e-0000-4000-8000-000000000755"])
            )
        );

        Assert.Equal("A27ER9006910246PL", query.NormalisedAccreditationNumber);
        Assert.Equal("R25ER9006910001PL", query.NormalisedRegistrationNumber);
        Assert.Equal("0b2c1d6e-0000-4000-8000-000000000755", query.NormalisedOperatorOrganisationId);
    }

    [Theory]
    [MemberData(nameof(ExactIdParams))]
    public void Validate_accepts_an_exact_id_of_50_characters_after_trimming(string key)
    {
        Assert.Empty(WorkItemQueryBinding.Validate(Query((key, [" " + new string('A', 50) + " "]))));
    }

    public static TheoryData<string, string, string> InvalidExactIdValues()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var key in new[] { "accreditationNumber", "registrationNumber", "operatorOrganisationId" })
        {
            data.Add(key, "", $"'{key}' must not be blank.");
            data.Add(key, "   ", $"'{key}' must not be blank.");
            data.Add(key, "\t\n", $"'{key}' must not be blank.");
            data.Add(key, "A27ER900\u00006910246PL", $"'{key}' must not contain control characters.");
            data.Add(key, "A27ER900\n6910246PL", $"'{key}' must not contain control characters.");
            data.Add(key, "A27ER900\u007F6910246PL", $"'{key}' must not contain control characters.");
            data.Add(key, new string('A', 51), $"'{key}' must be 50 characters or fewer.");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidExactIdValues))]
    public void Validate_rejects_a_blank_overlong_or_control_character_exact_id(
        string key,
        string value,
        string message
    )
    {
        var errors = WorkItemQueryBinding.Validate(Query((key, [value])));

        Assert.Equal([message], errors[key]);
    }

    [Theory]
    [MemberData(nameof(ExactIdParams))]
    public void Validate_rejects_a_repeated_exact_id(string key)
    {
        // Binding reads only the first value, so a second one would otherwise
        // be dropped without the caller knowing which record it got.
        foreach (var (first, second) in new[] { ("A1", "A2"), ("A1", "A1"), ("", "A1") })
        {
            var errors = WorkItemQueryBinding.Validate(Query((key, [first, second])));

            Assert.Equal([$"'{key}' must be sent once."], errors[key]);
        }
    }

    private static (BareFactory Factory, WebApplicationFactory<Program> App, CapturingLoggerProvider Logs) NewApp()
    {
        var factory = new BareFactory(environment: "Development");
        factory
            .MockPersistence.QueryAsync(Arg.Any<WorkItemQuery>(), Arg.Any<CancellationToken>())
            .Returns(new WorkItemPage(Array.Empty<WorkItem>(), 0, 1, 50));
        var logs = new CapturingLoggerProvider();
        var app = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILoggerFactory>();
                services.AddSingleton<ILoggerFactory>(_ =>
                    LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs))
                );
            })
        );
        return (factory, app, logs);
    }

    private static HttpClient Client(WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, CallerAccessPolicies.AdminUiClientIdDefault);
        client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultUserIdHeaderName, "entra-oid-123");
        return client;
    }

    [Theory]
    [InlineData("/work-items?assigned=maybe", "assigned")]
    [InlineData("/work-items?archived=", "archived")]
    [InlineData("/work-items?assigned=true&unassigned=true", "assigned")]
    [InlineData("/work-items?sort=last-modifed", "sort")]
    [InlineData("/work-items?q=a&q=b", "q")]
    [InlineData("/work-items?sort=&sort=status", "sort")]
    [InlineData("/work-items?dir=asc&dir=desc", "dir")]
    [InlineData("/work-items?sort=last-modified&dir=newest", "dir")]
    [InlineData("LONG_Q", "q")]
    [InlineData("/work-items?accreditationNumber=", "accreditationNumber")]
    [InlineData("/work-items?accreditationNumber=%20%20", "accreditationNumber")]
    [InlineData("/work-items?accreditationNumber=A27ER%00", "accreditationNumber")]
    [InlineData("/work-items?accreditationNumber=A27ER%0A9006910246PL", "accreditationNumber")]
    [InlineData("/work-items?accreditationNumber=A1&accreditationNumber=A2", "accreditationNumber")]
    [InlineData("LONG_ACCREDITATION_NUMBER", "accreditationNumber")]
    [InlineData("/work-items?registrationNumber=", "registrationNumber")]
    [InlineData("/work-items?registrationNumber=R25%0AER", "registrationNumber")]
    [InlineData("/work-items?registrationNumber=R1&registrationNumber=R2", "registrationNumber")]
    [InlineData("/work-items?operatorOrganisationId=%20", "operatorOrganisationId")]
    [InlineData("/work-items?operatorOrganisationId=org%00", "operatorOrganisationId")]
    [InlineData("/work-items?operatorOrganisationId=o1&operatorOrganisationId=o2", "operatorOrganisationId")]
    public async Task Invalid_params_answer_400_validation_problem_and_log_at_warning(string url, string field)
    {
        var (factory, app, logs) = NewApp();
        await using var _f = factory;
        await using var _a = app;
        using var client = Client(app);

        if (url == "LONG_Q")
        {
            url = "/work-items?q=" + new string('a', 101);
        }
        if (url == "LONG_ACCREDITATION_NUMBER")
        {
            url = "/work-items?accreditationNumber=" + new string('A', 51);
        }
        var response = await client.GetAsync(url, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>(
            TestContext.Current.CancellationToken
        );
        Assert.Equal("Invalid query", problem!.Title);
        Assert.True(problem.Errors.ContainsKey(field));
        var log = Assert.Single(logs.Records, r => r.Message == "Work item list query rejected");
        // A client's query mistake: Warning, not Error (it must not alert).
        Assert.Equal(LogLevel.Warning, log.Level);
        await factory
            .MockPersistence.DidNotReceive()
            .QueryAsync(Arg.Is<WorkItemQuery>(q => q.PageSize == 50), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Valid_params_reach_persistence()
    {
        var (factory, app, _) = NewApp();
        await using var _f = factory;
        await using var _a = app;
        using var client = Client(app);

        var response = await client.GetAsync(
            "/work-items?q=RA-9&assigned=false&archived=true&pageSize=50",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await factory
            .MockPersistence.Received(1)
            .QueryAsync(
                Arg.Is<WorkItemQuery>(q =>
                    q.Q == "RA-9" && q.Assigned == false && q.Archived == true && q.PageSize == 50
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Registration_number_and_organisation_id_reach_persistence_for_the_read_only_caller()
    {
        var (factory, app, _) = NewApp();
        await using var _f = factory;
        await using var _a = app;
        using var client = Client(app);

        var response = await client.GetAsync(
            "/work-items?registrationNumber=%20R25ER9006910001PL&operatorOrganisationId=0b2c1d6e-0000-4000-8000-000000000755%20&pageSize=100",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await factory
            .MockPersistence.Received(1)
            .QueryAsync(
                Arg.Is<WorkItemQuery>(q =>
                    q.NormalisedRegistrationNumber == "R25ER9006910001PL"
                    && q.NormalisedOperatorOrganisationId == "0b2c1d6e-0000-4000-8000-000000000755"
                    && q.NormalisedAccreditationNumber == null
                    && q.Archived == null
                    && q.PageSize == 100
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Accreditation_number_reaches_persistence_with_other_filters_for_the_read_only_caller()
    {
        var (factory, app, _) = NewApp();
        await using var _f = factory;
        await using var _a = app;
        using var client = Client(app);

        var response = await client.GetAsync(
            "/work-items?accreditationNumber=%20A27ER9006910246PL%20&typeId=add-overseas-site&pageSize=100",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await factory
            .MockPersistence.Received(1)
            .QueryAsync(
                Arg.Is<WorkItemQuery>(q =>
                    q.NormalisedAccreditationNumber == "A27ER9006910246PL"
                    && q.TypeIds!.Single() == "add-overseas-site"
                    && q.Archived == null
                    && q.PageSize == 100
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    // Odd but valid input goes to persistence as typed: regex and Mongo
    // operator characters are matched literally (an exact Eq, not a regex),
    // and a non-ASCII value is just a number that matches nothing.
    [InlineData("A27ER.*", "A27ER.*")]
    [InlineData("%7B%22%24ne%22%3Anull%7D", "{\"$ne\":null}")]
    [InlineData("A27%C3%89R9006910246PL", "A27\u00C9R9006910246PL")]
    public async Task Odd_but_valid_accreditation_numbers_reach_persistence_unchanged(string encoded, string expected)
    {
        var (factory, app, _) = NewApp();
        await using var _f = factory;
        await using var _a = app;
        using var client = Client(app);

        var response = await client.GetAsync(
            "/work-items?accreditationNumber=" + encoded,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await factory
            .MockPersistence.Received(1)
            .QueryAsync(
                Arg.Is<WorkItemQuery>(q => q.NormalisedAccreditationNumber == expected),
                Arg.Any<CancellationToken>()
            );
    }
}
