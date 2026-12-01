using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Workflows.StandardLifecycle;

// RA-720: a card payment's date is the UK calendar date it was paid, as GOV.UK Pay and the operator see it.
public sealed class CardPaymentDetailsTests
{
    private static CardPaymentDetails PaidAt(DateTime paidAt) => new(32800, 32800, "PR/PK/EXP/1", paidAt, "govpay-1");

    [Fact]
    public void A_payment_just_after_midnight_BST_is_dated_that_day()
    {
        // 00:30 BST on 2 June 2027.
        var payment = PaidAt(new DateTime(2027, 6, 1, 23, 30, 0, DateTimeKind.Utc));

        Assert.Equal(new DateOnly(2027, 6, 2), payment.PaidOn);
    }

    [Fact]
    public void A_payment_in_winter_is_dated_by_the_UTC_day()
    {
        var payment = PaidAt(new DateTime(2026, 12, 1, 23, 30, 0, DateTimeKind.Utc));

        Assert.Equal(new DateOnly(2026, 12, 1), payment.PaidOn);
    }
}
