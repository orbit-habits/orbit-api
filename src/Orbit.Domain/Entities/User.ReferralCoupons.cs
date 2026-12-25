namespace Orbit.Domain.Entities;

public partial class User
{
    private const char CouponSeparator = ',';

    /// <summary>
    /// The unused coupons that wait behind <see cref="ReferralCouponId"/>, oldest first, separated by commas.
    /// Null when no coupon waits.
    /// </summary>
    public string? WaitingReferralCouponIds { get; private set; }

    /// <summary>Keeps an earned coupon. The oldest unused coupon stays the one of the next purchase.</summary>
    public void AddReferralCoupon(string couponId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(couponId);
        var waiting = ReadWaitingCoupons();
        if (ReferralCouponId == couponId || waiting.Contains(couponId))
            return;
        waiting.Add(couponId);
        if (string.IsNullOrEmpty(ReferralCouponId))
            TakeNextCoupon(waiting);
        else
            WriteWaitingCoupons(waiting);
    }

    /// <summary>Removes the coupon that a purchase used, and makes the next unused coupon ready.</summary>
    public string? UseReferralCoupon()
    {
        var used = ReferralCouponId;
        TakeNextCoupon(ReadWaitingCoupons());
        return used;
    }

    /// <summary>Removes only this coupon, ready or waiting. False when the account does not hold it.</summary>
    public bool UseReferralCoupon(string couponId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(couponId);
        if (ReferralCouponId == couponId)
        {
            UseReferralCoupon();
            return true;
        }
        var waiting = ReadWaitingCoupons();
        if (!waiting.Remove(couponId))
            return false;
        WriteWaitingCoupons(waiting);
        return true;
    }

    /// <summary>The coupon that the next purchase uses: the ready one, or the oldest waiting one when no coupon is ready.</summary>
    public string? NextReferralCoupon() =>
        string.IsNullOrEmpty(ReferralCouponId) ? ReadWaitingCoupons().FirstOrDefault() : ReferralCouponId;

    /// <summary>
    /// Makes the oldest waiting coupon ready when no coupon is. A release that does not know the waiting coupons can use the
    /// ready one and leave the others behind it. True when the account changed.
    /// </summary>
    public bool ReadyWaitingReferralCoupon()
    {
        var waiting = ReadWaitingCoupons();
        if (!string.IsNullOrEmpty(ReferralCouponId) || waiting.Count == 0)
            return false;
        TakeNextCoupon(waiting);
        return true;
    }

    private void TakeNextCoupon(List<string> waiting)
    {
        ReferralCouponId = waiting.FirstOrDefault();
        WriteWaitingCoupons(waiting.Skip(1).ToList());
    }

    private List<string> ReadWaitingCoupons() =>
        [.. (WaitingReferralCouponIds ?? "").Split(CouponSeparator, StringSplitOptions.RemoveEmptyEntries)];

    private void WriteWaitingCoupons(List<string> waiting) =>
        WaitingReferralCouponIds = waiting.Count == 0 ? null : string.Join(CouponSeparator, waiting);
}
