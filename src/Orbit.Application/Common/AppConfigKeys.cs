namespace Orbit.Application.Common;

public static class AppConfigKeys
{
    public const string MaxActiveApiKeys = "MaxActiveApiKeys";
    public const string SendCodeEmailsPerIpPerDay = "SendCodeEmailsPerIpPerDay";
    public const string SendCodeEmailsPerDay = "SendCodeEmailsPerDay";
    public const string OnboardingAttestationCallsPerHour = "OnboardingAttestationCallsPerHour";
    public const string OnboardingAttestationCallsPerDay = "OnboardingAttestationCallsPerDay";
    public const string OnboardingEnrollAttemptsPerInstallPerHour = "OnboardingEnrollAttemptsPerInstallPerHour";
    public const string MaxHabitDepth = "MaxHabitDepth";
    public const string MaxTagsPerHabit = "MaxTagsPerHabit";
    public const string ReferralRewardDays = "ReferralRewardDays";
    public const string MaxReferrals = "MaxReferrals";
    public const string FreeMaxHabits = "FreeMaxHabits";
    public const string FreeAiMessagesPerDay = "FreeAiMessagesPerDay";
    public const string ProAiMessagesPerWeek = "ProAiMessagesPerWeek";
    public const string PhraseReadsPerDay = "PhraseReadsPerDay";
    public const string FreeAiCallsPerDay = "FreeAiCallsPerDay";
    public const string ProAiCallsPerWeek = "ProAiCallsPerWeek";
    public const string FreeAiMicroDollarsPerDay = "FreeAiMicroDollarsPerDay";
    public const string ProAiMicroDollarsPerWeek = "ProAiMicroDollarsPerWeek";
    /// <summary>
    /// Calls allow tool iterations. The spend limit is in millionths of a US dollar and stays far below the price of the
    /// plan: 0.50 US dollars a week is 2.17 a month. A call starts while the person is under the limit, so the last call can pass it.
    /// </summary>
    public const int DefaultFreeAiCallsPerDay = 110;
    public const int DefaultProAiCallsPerWeek = 2_200;
    public const long DefaultFreeAiMicroDollarsPerDay = 80_000;
    public const long DefaultProAiMicroDollarsPerWeek = 500_000;
    public const string DailySummaryProOnly = "DailySummaryProOnly";
    public const string SmartRescheduleProOnly = "SmartRescheduleProOnly";
    public const string RetrospectiveProOnly = "RetrospectiveProOnly";
    public const string MinSupportedVersion = "MinSupportedVersion";
    public const string RequireApiKeyCreationStepUp = "RequireApiKeyCreationStepUp";
}
