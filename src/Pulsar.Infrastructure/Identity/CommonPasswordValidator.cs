using Microsoft.AspNetCore.Identity;

namespace Pulsar.Infrastructure.Identity;

/// <summary>
/// Refuses the passwords tried first against any account, which twelve characters alone let through: one character or a
/// short piece repeated (<c>111111111111</c>, <c>abcabcabcabc</c>), a run of neighbours (<c>123456789012</c>,
/// <c>abcdefghijkl</c>), a common word with digits or symbols around it (<c>password1234</c>, <c>Qwerty123456!</c>), and
/// one that holds the account's own name. The lockout allows five guesses each quarter of an hour, for as long as
/// someone cares to try: these are the guesses that would be made.
/// </summary>
public sealed class CommonPasswordValidator : IPasswordValidator<PulsarUser>
{
    public const string ErrorCode = "PasswordTooCommon";

    // What is left of a password once its digits, spaces and symbols are gone, in lower case: these alone, or repeated.
    private static readonly HashSet<string> s_commonWords = new(StringComparer.Ordinal)
    {
        "password", "passwort", "contrasena", "contraseña", "motdepasse", "senha", "qwerty", "qwertyuiop", "qwertz", "azerty", "asdfgh", "asdfghjkl",
        "zxcvbn", "zxcvbnm", "letmein", "welcome", "admin", "administrator", "administrador", "root", "superuser", "iloveyou", "monkey", "dragon",
        "football", "baseball", "master", "sunshine", "princess", "changeme", "default", "secret", "pulsar", "pulsarpanel", "minecraft", "gameserver",
        "server", "login", "guest", "test", "testing", "abc", "abcd", "trustno", "starwars", "whatever", "freedom", "shadow", "superman", "batman",
    };

    public Task<IdentityResult> ValidateAsync(UserManager<PulsarUser> manager, PulsarUser user, string? password)
    {
        ArgumentNullException.ThrowIfNull(user);
        return Task.FromResult(password is not null && IsCommon(password, user.UserName)
            ? IdentityResult.Failed(new IdentityError
            {
                Code = ErrorCode,
                Description = "This password is one of the first anyone would guess (a repeated piece, a run like 1234, a common word with numbers, or your user name): choose another.",
            })
            : IdentityResult.Success);
    }

    public static bool IsCommon(string password, string? userName)
    {
        ArgumentNullException.ThrowIfNull(password);
        var lower = password.ToLowerInvariant();
        if (lower.Length == 0)
        {
            return false;
        }

        if (userName is { Length: >= 4 } && lower.Contains(userName.ToLowerInvariant(), StringComparison.Ordinal))
        {
            return true;
        }

        if (IsRepeated(lower) || IsRun(lower))
        {
            return true;
        }

        var letters = new string([.. lower.Where(char.IsLetter)]);
        return letters.Length == 0
            ? IsRepeated(new string([.. lower.Where(char.IsDigit)])) || IsRun(new string([.. lower.Where(char.IsDigit)]))
            : s_commonWords.Contains(letters) || s_commonWords.Any(word => IsRepeatOf(letters, word));
    }

    /// <summary>One piece of up to half the text, repeated to make all of it (the last repeat may be cut short).</summary>
    private static bool IsRepeated(string text)
    {
        for (var unit = 1; unit <= text.Length / 2 && unit <= 6; unit++)
        {
            var repeats = true;
            for (var i = unit; i < text.Length && repeats; i++)
            {
                repeats = text[i] == text[i - unit];
            }

            if (repeats)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Each character the neighbour of the one before, up or down, digits wrapping from 9 to 0 (1234567890, lkjihgfedcba).</summary>
    private static bool IsRun(string text)
    {
        if (text.Length < 4)
        {
            return false;
        }

        foreach (var step in (int[])[1, -1])
        {
            var run = true;
            for (var i = 1; i < text.Length && run; i++)
            {
                var (previous, current) = (text[i - 1], text[i]);
                run = current - previous == step
                    || (char.IsAsciiDigit(previous) && char.IsAsciiDigit(current) && ((step == 1 && previous == '9' && current == '0') || (step == -1 && previous == '0' && current == '9')));
            }

            if (run)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRepeatOf(string text, string word) =>
        text.Length > word.Length && text.Length % word.Length == 0 && string.Concat(Enumerable.Repeat(word, text.Length / word.Length)) == text;
}
