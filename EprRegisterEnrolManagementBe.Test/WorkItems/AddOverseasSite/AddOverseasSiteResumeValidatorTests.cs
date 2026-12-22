using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddOverseasSite;

/// <summary>RA-698 (MBE-4): validation of the operator backend's resume-from-query body.</summary>
public sealed class AddOverseasSiteResumeValidatorTests
{
    private static readonly AddOverseasSiteResponder s_responder = new("Ada Operator", "ada@example.test", "Director");

    private static AddOverseasSiteResumeRequest Request(
        AddOverseasSiteResponder? responder = null,
        Dictionary<string, string?>? site = null,
        IReadOnlyList<AddOverseasSiteInterimSiteChange>? interimSites = null,
        IReadOnlyList<AddOverseasSiteBesFile>? besFiles = null,
        IReadOnlyList<string>? removedBesFileIds = null,
        IReadOnlyList<AddOverseasSiteAddedInterimSite>? addedInterimSites = null,
        IReadOnlyList<AddOverseasSiteRemovedInterimSite>? removedInterimSites = null
    ) =>
        new(
            responder ?? s_responder,
            DateTime.UtcNow,
            site,
            interimSites,
            besFiles,
            removedBesFileIds,
            addedInterimSites,
            removedInterimSites
        );

    private static AddOverseasSiteAddedInterimSite Added(
        Guid? changeId = null,
        string? siteName = "Valencia Interim",
        List<string>? operationCodes = null
    ) =>
        new(
            changeId ?? Guid.NewGuid(),
            new AddOverseasSiteInterimDetails(
                "Spain",
                siteName,
                "1 Calle Mayor",
                null,
                "Valencia",
                null,
                null,
                "Ana Lopez",
                "ana@example.test",
                "+34 600 000 000",
                operationCodes ?? ["R12"]
            )
        );

    // RA-856 AC02B: an interim site's country and recycling operations can be changed in a response.
    [Fact]
    public void A_changed_interim_country_and_operations_are_valid() =>
        Assert.Null(
            AddOverseasSiteResumeValidator.Validate(
                Request(
                    interimSites:
                    [
                        new(7, "I-001", new() { ["country"] = "France", ["operationCodes"] = "R12,R4" }),
                    ]
                )
            )
        );

    [Fact]
    public void An_ORSs_own_country_and_operations_stay_locked() =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.UnknownSiteFieldMessage,
            AddOverseasSiteResumeValidator.Validate(Request(site: new() { ["country"] = "France" }))
        );

    [Fact]
    public void An_added_interim_site_alone_is_valid() =>
        Assert.Null(AddOverseasSiteResumeValidator.Validate(Request(addedInterimSites: [Added()])));

    [Fact]
    public void A_removed_interim_site_alone_is_valid_named_by_id_number_or_change_id()
    {
        Assert.Null(AddOverseasSiteResumeValidator.Validate(Request(removedInterimSites: [new(7, null, null)])));
        Assert.Null(AddOverseasSiteResumeValidator.Validate(Request(removedInterimSites: [new(null, "I-001", null)])));
        Assert.Null(AddOverseasSiteResumeValidator.Validate(Request(removedInterimSites: [new(null, null, Guid.NewGuid())])));
    }

    [Fact]
    public void A_removed_interim_site_must_be_identified() =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.RemovedInterimSiteNotIdentifiedMessage,
            AddOverseasSiteResumeValidator.Validate(Request(removedInterimSites: [new(null, " ", null)]))
        );

    [Fact]
    public void An_added_interim_site_needs_every_required_detail_and_a_recycling_operation()
    {
        Assert.Equal(
            AddOverseasSiteResumeValidator.AddedInterimSiteInvalidMessage,
            AddOverseasSiteResumeValidator.Validate(Request(addedInterimSites: [Added(siteName: " ")]))
        );
        Assert.Equal(
            AddOverseasSiteResumeValidator.AddedInterimSiteInvalidMessage,
            AddOverseasSiteResumeValidator.Validate(Request(addedInterimSites: [Added(operationCodes: [])]))
        );
        Assert.Equal(
            AddOverseasSiteResumeValidator.AddedInterimSiteInvalidMessage,
            AddOverseasSiteResumeValidator.Validate(Request(addedInterimSites: [new(null, new AddOverseasSiteInterimDetails(null, null, null, null, null, null, null, null, null, null, null))]))
        );
    }

    private static AddOverseasSiteBesFile BesFile(string? fileId = "f-1", string? s3Key = "bes/f-1.pdf") =>
        new(fileId, "evidence.pdf", "application/pdf", s3Key, "bucket", "2026-01-01", "2027-01-01");

    [Fact]
    public void A_changed_site_field_is_valid() =>
        Assert.Null(AddOverseasSiteResumeValidator.Validate(Request(site: new() { ["siteName"] = "New name" })));

    [Fact]
    public void A_changed_interim_site_is_valid() =>
        Assert.Null(
            AddOverseasSiteResumeValidator.Validate(
                Request(interimSites: [new(7, "I-001", new() { ["postcode"] = "AB1 2CD" })])
            )
        );

    // RA-667: an interim site the request adds is named by its add change's id alone.
    [Fact]
    public void A_changed_added_interim_site_named_by_its_change_id_is_valid() =>
        Assert.Null(
            AddOverseasSiteResumeValidator.Validate(
                Request(interimSites: [new(null, null, new() { ["siteName"] = "Corrected" }, Guid.NewGuid())])
            )
        );

    [Fact]
    public void A_new_bes_file_alone_is_valid() =>
        Assert.Null(AddOverseasSiteResumeValidator.Validate(Request(besFiles: [BesFile()])));

    [Fact]
    public void A_removed_bes_file_alone_is_valid() =>
        Assert.Null(AddOverseasSiteResumeValidator.Validate(Request(site: new(), removedBesFileIds: ["f-1"])));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void A_removed_bes_file_id_must_not_be_blank(string? id) =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.RemovedBesFileIdInvalidMessage,
            AddOverseasSiteResumeValidator.Validate(Request(removedBesFileIds: [id!]))
        );

    [Fact]
    public void A_removed_bes_file_id_is_length_capped() =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.RemovedBesFileIdInvalidMessage,
            AddOverseasSiteResumeValidator.Validate(
                Request(removedBesFileIds: [new string('x', AddOverseasSiteResumeRules.MaxValueLength + 1)])
            )
        );

    [Fact]
    public void A_response_that_changes_nothing_is_refused() =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.NothingChangedMessage,
            AddOverseasSiteResumeValidator.Validate(Request(site: new(), interimSites: [], besFiles: []))
        );

    [Fact]
    public void A_missing_body_is_refused() =>
        Assert.Equal(AddOverseasSiteResumeValidator.MissingResponderMessage, AddOverseasSiteResumeValidator.Validate(null));

    [Theory]
    [InlineData(null, "a@example.test", "Director")]
    [InlineData("Ada", "", "Director")]
    [InlineData("Ada", "a@example.test", "  ")]
    public void The_responder_needs_a_name_email_and_role(string? name, string? email, string? role) =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.MissingResponderMessage,
            AddOverseasSiteResumeValidator.Validate(
                Request(new AddOverseasSiteResponder(name, email, role), site: new() { ["siteName"] = "x" })
            )
        );

    [Theory]
    [InlineData("country")]
    [InlineData("latitude")]
    [InlineData("orsId")]
    [InlineData("operationCodes")]
    [InlineData("baselCodes")]
    [InlineData("conditionsOfExport")]
    [InlineData("chargePence")]
    public void A_locked_or_unknown_site_field_is_refused(string field) =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.UnknownSiteFieldMessage,
            AddOverseasSiteResumeValidator.Validate(Request(site: new() { [field] = "x" }))
        );

    // RA-935: an approved ORS's update may add the Basel codes, recycling operations and conditions of export the ORS
    // holds none of, so its route accepts them; country and the rest stay locked there too.
    [Theory]
    [InlineData("baselCodes", "B3011")]
    [InlineData("baselCodes", "B3011,GB040,B1010")]
    [InlineData("operationCodes", "R3")]
    [InlineData("operationCodes", "R3,R4")]
    [InlineData("conditionsOfExport", "true")]
    [InlineData("conditionsOfExport", "false")]
    public void An_added_ORS_answer_is_valid_where_the_route_accepts_them(string field, string value) =>
        Assert.Null(
            AddOverseasSiteResumeValidator.Validate(Request(site: new() { [field] = value }), acceptsAddedOrsAnswers: true)
        );

    // RA-935: the message spells the Basel slot count out, so a change to the slots must change it too.
    [Fact]
    public void The_added_ORS_answer_message_states_the_Basel_slot_count()
    {
        Assert.Equal(3, AddOverseasSiteResumeRules.MaxBaselCodes);
        Assert.StartsWith(
            "site.baselCodes must be one to three codes,",
            AddOverseasSiteResumeValidator.AddedOrsAnswerInvalidMessage,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("country")]
    [InlineData("latitude")]
    [InlineData("chargePence")]
    public void A_locked_site_field_stays_refused_where_added_answers_are_accepted(string field) =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.UnknownSiteFieldMessage,
            AddOverseasSiteResumeValidator.Validate(Request(site: new() { [field] = "x" }), acceptsAddedOrsAnswers: true)
        );

    [Theory]
    [InlineData("baselCodes", null)]
    [InlineData("baselCodes", "")]
    [InlineData("baselCodes", "B3011, ")]
    [InlineData("baselCodes", "B3011,GB040,B1010,B1020")]
    [InlineData("operationCodes", null)]
    [InlineData("operationCodes", " ")]
    [InlineData("operationCodes", "R3,,R4")]
    [InlineData("conditionsOfExport", null)]
    [InlineData("conditionsOfExport", "yes")]
    [InlineData("conditionsOfExport", "True")]
    public void An_added_ORS_answer_must_be_a_value_it_can_hold(string field, string? value) =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.AddedOrsAnswerInvalidMessage,
            AddOverseasSiteResumeValidator.Validate(Request(site: new() { [field] = value }), acceptsAddedOrsAnswers: true)
        );

    // RA-856 AC02B: an interim site's country and operations are no longer locked; its rejected loads never apply.
    [Theory]
    [InlineData("rejectedLoadsArrangements")]
    public void A_locked_interim_site_field_is_refused(string field) =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.UnknownInterimSiteFieldMessage,
            AddOverseasSiteResumeValidator.Validate(Request(interimSites: [new(7, "I-001", new() { [field] = "x" })]))
        );

    [Fact]
    public void An_interim_site_change_must_name_its_site() =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.InterimSiteNotIdentifiedMessage,
            AddOverseasSiteResumeValidator.Validate(
                Request(interimSites: [new(null, " ", new() { ["siteName"] = "x" })])
            )
        );

    [Fact]
    public void A_value_over_the_length_cap_is_refused() =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.FieldTooLongMessage,
            AddOverseasSiteResumeValidator.Validate(
                Request(site: new() { ["siteName"] = new string('x', AddOverseasSiteResumeRules.MaxValueLength + 1) })
            )
        );

    [Theory]
    [InlineData(null, "bes/f-1.pdf")]
    [InlineData("f-1", null)]
    public void A_bes_file_needs_an_id_and_an_s3_key(string? fileId, string? s3Key) =>
        Assert.Equal(
            AddOverseasSiteResumeValidator.BesFileIncompleteMessage,
            AddOverseasSiteResumeValidator.Validate(Request(besFiles: [BesFile(fileId, s3Key)]))
        );
}
