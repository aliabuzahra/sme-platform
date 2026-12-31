namespace Sme.Identity.Auth;

/// <summary>Bound from the <c>Otp</c> section.</summary>
public sealed class OtpOptions
{
    public const string SectionName = "Otp";

    /// <summary>Keeps the last code in memory and logs it. Development only.</summary>
    public const string FakeSender = "fake";

    /// <summary>Delivers nothing. The default until Notifications sends real messages (UC-012).</summary>
    public const string NoSender = "none";

    public string Sender { get; set; } = NoSender;

    public int Digits { get; set; } = 6;

    public int LifetimeSeconds { get; set; } = 5 * 60;

    /// <summary>Guesses allowed against one code before a new one must be requested.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>A phone may not get more than this many codes within <see cref="RequestWindowSeconds"/>.</summary>
    public int MaxRequestsPerWindow { get; set; } = 3;

    public int RequestWindowSeconds { get; set; } = 10 * 60;

    /// <summary>Codes per phone in 24 hours. Bounds how many guesses can be bought by asking again.</summary>
    public int MaxRequestsPerDay { get; set; } = 10;
}
