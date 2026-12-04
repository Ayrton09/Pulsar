using Microsoft.AspNetCore.Identity;
using Pulsar.Domain.Common;

namespace Pulsar.Infrastructure.Identity;

/// <summary>
/// A panel user (table <c>users</c>). Lives in Infrastructure because it is an ASP.NET Core Identity type; the rest of
/// the system only knows <see cref="UserId"/> (ADR-0009).
/// </summary>
public sealed class PulsarUser : IdentityUser<UserId>
{
    public const int MaxUserNameLength = 64;
    public const int MaxDisplayNameLength = 128;

    public string? DisplayName { get; set; }

    /// <summary>A disabled user cannot sign in; existing sessions end at the next security stamp validation.</summary>
    /// <summary>How many rounds of PBKDF2 a password is hashed with.</summary>
    public const int PasswordHashIterations = 210_000;

    /// <summary>
    /// A hash of no account's password, made as the accounts' are: verified when a sign-in names no user, so that path
    /// costs what a real one does (no user is told apart by how long the answer takes).
    /// </summary>
    public static string TimingEqualizerHash(string text) =>
        new PasswordHasher<PulsarUser>(Microsoft.Extensions.Options.Options.Create(new PasswordHasherOptions { IterationCount = PasswordHashIterations }))
            .HashPassword(new PulsarUser(), text);

    public bool IsDisabled { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }

    /// <summary>What another system (a billing system) calls the user, to find them again (Pulsar 1.0.24; <c>ExternalIds</c>).</summary>
    public string? ExternalId { get; set; }
}
