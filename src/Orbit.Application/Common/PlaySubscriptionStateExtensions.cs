namespace Orbit.Application.Common;

public static class PlaySubscriptionStateExtensions
{
    /// <summary>
    /// True only when Google reports an active subscription that is specifically the configured
    /// Orbit Pro product on a recognized (monthly or yearly) base plan. Guards entitlement against
    /// any other active subscription that could exist under the same Play package (an active
    /// subscription alone must never grant Pro).
    /// </summary>
    public static bool GrantsOrbitPro(this PlaySubscriptionState state, GooglePlaySettings settings) =>
        state.IsActive
        && state.Interval is not null
        && string.Equals(state.ProductId, settings.ProductId, StringComparison.Ordinal);

    /// <summary>
    /// The Orbit account that Google names for the purchase, or for the expired subscription that it follows.
    /// Null when Google names no account.
    /// </summary>
    public static Guid? AccountId(this PlaySubscriptionState state) =>
        Guid.TryParse(state.ObfuscatedAccountId ?? state.ExpiredAccountId, out var accountId) ? accountId : null;

    /// <summary>True when the stored token is this purchase or the purchase that this one follows.</summary>
    public static bool Follows(this PlaySubscriptionState state, string purchaseToken, string? storedToken) =>
        !string.IsNullOrEmpty(storedToken)
        && (storedToken == purchaseToken || storedToken == state.LinkedPurchaseToken || storedToken == state.ExpiredPurchaseToken);

    /// <summary>The account to give to Google with the acknowledgement, only for a subscription made again in the Play store.</summary>
    public static Guid? AccountToAttach(this PlaySubscriptionState state, Guid userId) =>
        state.ObfuscatedAccountId is null && (state.ExpiredAccountId ?? state.ExpiredPurchaseToken) is not null ? userId : null;
}
