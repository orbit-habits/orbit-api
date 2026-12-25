namespace Orbit.Application.Common;

/// <summary>What Orbit writes on a Stripe checkout and reads again when it is paid.</summary>
public static class CheckoutMetadata
{
    public const string UserId = "userId";
    public const string ReferralCoupon = "referralCouponId";

    /// <summary>
    /// Stripe removes a key with an empty value, and a checkout with no key is one from before this field:
    /// https://docs.stripe.com/api/metadata
    /// </summary>
    public const string NoReferralCoupon = "none";
}
