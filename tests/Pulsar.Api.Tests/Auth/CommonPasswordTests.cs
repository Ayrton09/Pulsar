using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Pulsar.Infrastructure.Identity;

namespace Pulsar.Api.Tests.Auth;

/// <summary>
/// Twelve characters alone let through the first passwords anyone tries (audit of 1.1.4): the lockout allows five guesses
/// each quarter of an hour, for ever.
/// </summary>
public sealed class CommonPasswordTests
{
    [Theory]
    [InlineData("111111111111")]
    [InlineData("abcabcabcabc")]
    [InlineData("121212121212")]
    [InlineData("123456789012")]
    [InlineData("abcdefghijkl")]
    [InlineData("zyxwvutsrqpon")]
    [InlineData("password1234")]
    [InlineData("Password1234!")]
    [InlineData("PASSWORD_2026_")]
    [InlineData("Qwerty123456!")]
    [InlineData("passwordpassword")]
    [InlineData("administrator1")]
    [InlineData("Pulsar2026!!!!")]
    [InlineData("1234-5678-9012")]
    public void TheFirstGuessesAreRefused(string password) => Assert.True(CommonPasswordValidator.IsCommon(password, "someone"));

    [Theory]
    [InlineData("correct horse battery staple")]
    [InlineData("a password for tests")]
    [InlineData("the new password here")]
    [InlineData("test password")]
    [InlineData("k3Jq!9vTz0mW")]
    [InlineData("482915730664")]
    [InlineData("mi perro Toby 2019")]
    [InlineData("race-password")]
    public void WhatNobodyWouldGuessFirstIsTaken(string password) => Assert.False(CommonPasswordValidator.IsCommon(password, "someone"));

    [Fact]
    public void APasswordThatHoldsTheAccountsNameIsRefused()
    {
        Assert.True(CommonPasswordValidator.IsCommon("Walter-is-here-42", "walter"));
        Assert.False(CommonPasswordValidator.IsCommon("Walter-is-here-42", "ana"));
        Assert.False(CommonPasswordValidator.IsCommon("a longer sentence", "al")); // a name too short to say anything
    }

    [Fact]
    public async Task TheValidatorSaysWhy()
    {
        var result = await new CommonPasswordValidator().ValidateAsync(null!, new PulsarUser { UserName = "someone" }, "password1234");

        Assert.Equal(CommonPasswordValidator.ErrorCode, Assert.Single(result.Errors).Code);
        Assert.True((await new CommonPasswordValidator().ValidateAsync(null!, new PulsarUser { UserName = "someone" }, "a password for tests")).Succeeded);
    }

    /// <summary>What a stolen database costs to guess: the count OWASP gives for PBKDF2-HMAC-SHA512, not the framework's.</summary>
    [Fact]
    public void AHashMadeWithFewerRoundsIsStillRightAndIsMadeAgain()
    {
        var user = new PulsarUser();
        var old = new PasswordHasher<PulsarUser>().HashPassword(user, "a password for tests");
        var hasher = new PasswordHasher<PulsarUser>(Options.Create(new PasswordHasherOptions { IterationCount = PulsarUser.PasswordHashIterations }));

        Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, hasher.VerifyHashedPassword(user, old, "a password for tests"));
        Assert.Equal(PasswordVerificationResult.Success, hasher.VerifyHashedPassword(user, hasher.HashPassword(user, "a password for tests"), "a password for tests"));
        Assert.Equal(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(user, PulsarUser.TimingEqualizerHash("x"), "a password for tests"));
        Assert.True(PulsarUser.PasswordHashIterations >= 210_000);
    }
}
