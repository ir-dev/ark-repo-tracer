using System.Text;

namespace ArkRepoTracer.Tests;

/// <summary>
/// Credential-shaped test values, put together at run time. No token-shaped literal is ever written in this
/// repository, so a secret scanner reading the source has nothing to find, and nothing here was ever real.
/// </summary>
internal static class Fake
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    /// <summary>A repeatable run of mixed characters: the same seed always gives the same text.</summary>
    public static string Chars(int length, int seed = 7, string alphabet = Alphabet)
    {
        var sb = new StringBuilder(length);
        var state = (uint)seed * 2654435761u + 12345u;
        for (var i = 0; i < length; i++)
        {
            state = state * 1664525u + 1013904223u;
            sb.Append(alphabet[(int)((state >> 8) % (uint)alphabet.Length)]);
        }
        return sb.ToString();
    }

    public static string GitHubToken(int seed = 7) => "gh" + "p_" + Chars(36, seed);
    public static string AwsKeyId(int seed = 7) => "AK" + "IA" + Chars(16, seed, "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567");
    public static string StripeKey(int seed = 7) => "sk" + "_live_" + Chars(24, seed);
    public static string Password(int seed = 7) => "Zq" + Chars(14, seed) + "!9";
}
