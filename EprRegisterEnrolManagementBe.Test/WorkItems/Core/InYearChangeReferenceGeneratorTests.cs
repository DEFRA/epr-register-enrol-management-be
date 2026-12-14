using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-492: the in-year change reference format, <c>IYC-{code}-{year}-{sequence}</c>
/// with one sequence per change type per year. RA-492 also decided that the year
/// is mandatory. RA-739 moved the start to 1. RA-497 shortened the sequence to
/// 4 digits for every change type: each counter starts at 0001 and wraps back to
/// 0001 after 9999.
/// </summary>
public sealed class InYearChangeReferenceGeneratorTests
{
    private readonly IReferenceSequenceStore _store = Substitute.For<IReferenceSequenceStore>();
    private readonly InYearChangeReferenceGenerator _generator;

    public InYearChangeReferenceGeneratorTests()
    {
        _store.NextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1L);
        _generator = new InYearChangeReferenceGenerator(_store);
    }

    [Fact]
    public async Task GenerateAsync_formats_the_agreed_example_reference()
    {
        _store.NextAsync("IYC-ORS-2026", Arg.Any<CancellationToken>()).Returns(21L);

        var reference = await _generator.GenerateAsync(
            "ORS",
            new BsonDocument { ["accreditationYear"] = 2026 },
            TestContext.Current.CancellationToken
        );

        Assert.Equal("IYC-ORS-2026-0021", reference);
    }

    [Fact]
    public async Task GenerateAsync_allocates_from_a_per_change_type_per_year_sequence_key()
    {
        await _generator.GenerateAsync(
            "ORS",
            new BsonDocument { ["accreditationYear"] = 2026 },
            TestContext.Current.CancellationToken
        );
        await _generator.GenerateAsync(
            "SIP",
            new BsonDocument { ["accreditationYear"] = 2026 },
            TestContext.Current.CancellationToken
        );
        await _generator.GenerateAsync(
            "ORS",
            new BsonDocument { ["accreditationYear"] = 2027 },
            TestContext.Current.CancellationToken
        );

        await _store.Received(1).NextAsync("IYC-ORS-2026", Arg.Any<CancellationToken>());
        await _store.Received(1).NextAsync("IYC-SIP-2026", Arg.Any<CancellationToken>());
        await _store.Received(1).NextAsync("IYC-ORS-2027", Arg.Any<CancellationToken>());
    }

    // RA-739: the store hands out 1, 2, 3, ... per key. RA-497: the reference
    // shows 0001 to 9999 for every change type, then wraps back to 0001; 0000
    // is never shown.
    [Theory]
    [InlineData("ORS", 1L, "IYC-ORS-2026-0001")]
    [InlineData("ORS", 2L, "IYC-ORS-2026-0002")]
    [InlineData("ORS", 9999L, "IYC-ORS-2026-9999")]
    [InlineData("ORS", 10000L, "IYC-ORS-2026-0001")]
    [InlineData("ORS", 10001L, "IYC-ORS-2026-0002")]
    [InlineData("ORS", 19998L, "IYC-ORS-2026-9999")]
    [InlineData("ORS", 19999L, "IYC-ORS-2026-0001")]
    [InlineData("TON", 1L, "IYC-TON-2026-0001")]
    [InlineData("TON", 9999L, "IYC-TON-2026-9999")]
    [InlineData("TON", 10000L, "IYC-TON-2026-0001")]
    public async Task GenerateAsync_shows_a_4_digit_sequence_from_0001_wrapping_to_0001_after_9999(
        string changeTypeCode,
        long sequence,
        string expected
    )
    {
        _store.NextAsync($"IYC-{changeTypeCode}-2026", Arg.Any<CancellationToken>()).Returns(sequence);

        var reference = await _generator.GenerateAsync(
            changeTypeCode,
            new BsonDocument { ["accreditationYear"] = 2026 },
            TestContext.Current.CancellationToken
        );

        Assert.Equal(expected, reference);
    }

    public static TheoryData<BsonValue> NumericYearRepresentations =>
        new() { new BsonInt32(2026), new BsonInt64(2026L), new BsonDouble(2026.0) };

    [Theory]
    [MemberData(nameof(NumericYearRepresentations))]
    public void Validate_accepts_any_whole_numeric_four_digit_year(BsonValue year)
    {
        var payload = new BsonDocument { ["accreditationYear"] = year };

        Assert.Null(_generator.Validate(payload));
        Assert.True(AccreditationYear.TryRead(payload, out var resolved));
        Assert.Equal(2026, resolved);
    }

    public static TheoryData<BsonValue> UnusableYears =>
        new()
        {
            new BsonString("2026"),
            BsonNull.Value,
            new BsonInt32(26),
            new BsonInt32(999),
            new BsonInt32(10000),
            new BsonInt32(-2026),
            new BsonDouble(2026.5),
            new BsonDouble(double.NaN),
            new BsonInt64(long.MaxValue),
            new BsonDecimal128(Decimal128.MaxValue),
        };

    [Theory]
    [MemberData(nameof(UnusableYears))]
    public void Validate_rejects_an_unusable_year(BsonValue year)
    {
        Assert.Equal(
            "payload.accreditationYear must be a 4-digit year for an in-year change.",
            _generator.Validate(new BsonDocument { ["accreditationYear"] = year })
        );
    }

    [Fact]
    public void Validate_rejects_a_payload_without_the_field()
    {
        Assert.NotNull(_generator.Validate(new BsonDocument()));
    }

    [Fact]
    public async Task GenerateAsync_rejects_a_payload_without_a_usable_year_without_allocating()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _generator.GenerateAsync("ORS", new BsonDocument(), TestContext.Current.CancellationToken)
        );
        await _store.DidNotReceive().NextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GenerateAsync_rejects_a_blank_change_type_code_without_allocating()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _generator.GenerateAsync(
                " ",
                new BsonDocument { ["accreditationYear"] = 2026 },
                TestContext.Current.CancellationToken
            )
        );
        await _store.DidNotReceive().NextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
