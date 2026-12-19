using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("settings file")]
public class BetaReadinessTests
{
    [Fact]
    public void Keys_are_stored_encrypted_and_never_as_user_environment_variables()
    {
        var before = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY", EnvironmentVariableTarget.User);
        try
        {
            BuiltinProviders.SaveKey(BuiltinProviders.DeepSeek, "  sk-test-123  ");
            Assert.Equal("sk-test-123", BuiltinProviders.Key(BuiltinProviders.DeepSeek));             // the stored key wins
            Assert.Equal(before, Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY", EnvironmentVariableTarget.User));
            var raw = File.ReadAllBytes(KeyStore.FilePath);
            Assert.DoesNotContain("sk-test-123", System.Text.Encoding.UTF8.GetString(raw));           // encrypted on disk
            BuiltinProviders.ForgetKeys();
            Assert.Null(KeyStore.Get("DEEPSEEK_API_KEY"));
            Assert.False(File.Exists(KeyStore.FilePath));
        }
        finally { KeyStore.ForgetAll(); }
    }

    [Fact]
    public void Dpapi_round_trips() =>
        Assert.Equal(new byte[] { 1, 2, 3 }, KeyStore.Unprotect(KeyStore.Protect(new byte[] { 1, 2, 3 })));

    [Theory]
    [InlineData("msedge", "Summarise this page")]
    [InlineData("EXCEL", "formula")]
    [InlineData("Code", "Explain this code")]
    [InlineData("unknownapp", "What am I looking at")]
    public void Starters_fit_the_app_in_front(string process, string expected) =>
        Assert.Contains(FirstLook.Starters(process), s => s.Contains(expected));

    [Fact]
    public void The_first_look_prompt_points_greets_once_and_then_disappears()
    {
        var first = FirstLook.PromptFor(3, "Sam", firstTurn: true);
        Assert.Contains("element=\"N\"", first);
        Assert.Contains("Greet them once by name (Sam)", first);
        Assert.DoesNotContain("Greet", FirstLook.PromptFor(2, "Sam", firstTurn: false));
        Assert.Equal("", FirstLook.PromptFor(0, "Sam", firstTurn: false));
        Assert.Equal(0, new Settings().OnboardingTurns);   // an existing install never gets it
    }
}
