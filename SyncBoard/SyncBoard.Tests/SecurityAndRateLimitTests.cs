using System.Diagnostics;
using SyncBoard.Agent;
using SyncBoard.Core.Security;
using Xunit;

namespace SyncBoard.Tests;

public sealed class SecurityAndRateLimitTests
{
    [Fact]
    public void RoomCode_GeneratesValidUniqueCodes()
    {
        var seen = new HashSet<string>();
        for (int i = 0; i < 100; i++)
        {
            var code = RoomCode.Generate();
            Assert.True(RoomCode.IsValid(code), $"Generated invalid code: {code}");
            seen.Add(code);
        }
        Assert.Equal(100, seen.Count);
    }

    [Theory]
    [InlineData(" sb-a82k93 ", "SB-A82K93", true)]
    [InlineData("SB-O0I123", "SB-O0I123", false)] // ambiguous chars O, 0, I, 1 excluded
    [InlineData("INVALID", "INVALID", false)]
    public void RoomCode_NormalizeAndValidate(string raw, string normalized, bool valid)
    {
        var n = RoomCode.Normalize(raw);
        Assert.Equal(normalized, n);
        Assert.Equal(valid, RoomCode.IsValid(n));
    }

    [Fact]
    public void SecretHasher_Pbkdf2_HashesSaltsAndVerifies()
    {
        var h1 = SecretHasher.Hash("secret-1234");
        var h2 = SecretHasher.Hash("secret-1234");

        Assert.NotEqual(h1, h2); // unique random salt every time
        Assert.True(SecretHasher.Verify("secret-1234", h1));
        Assert.True(SecretHasher.Verify("secret-1234", h2));
        Assert.False(SecretHasher.Verify("wrong-pass", h1));
        Assert.False(SecretHasher.Verify("secret-1234", "corrupted.hash"));
    }

    [Fact]
    public void TokenBucket_EnforcesBurstAndRefillsDeterministically()
    {
        var bucket = new TokenBucket(ratePerSecond: 10, burst: 3);
        long t0 = Stopwatch.GetTimestamp();

        // Burst of 3 succeeds immediately; 4th is rejected.
        Assert.True(bucket.TryTake(t0));
        Assert.True(bucket.TryTake(t0));
        Assert.True(bucket.TryTake(t0));
        Assert.False(bucket.TryTake(t0));

        // After 100ms at 10 tokens/sec -> 1 token refilled.
        long t1 = t0 + Stopwatch.Frequency / 10;
        Assert.True(bucket.TryTake(t1));
        Assert.False(bucket.TryTake(t1));

        // After 1 full second -> refills up to burst cap (3), never beyond.
        long t2 = t1 + Stopwatch.Frequency;
        Assert.True(bucket.TryTake(t2));
        Assert.True(bucket.TryTake(t2));
        Assert.True(bucket.TryTake(t2));
        Assert.False(bucket.TryTake(t2));
    }

    [Fact]
    public void PairingCode_NormalizesFormatsAndMatchesConstantTime()
    {
        var code = PairingCode.Generate();
        Assert.Equal(9, code.Length);
        Assert.Equal('-', code[4]);

        var lowerNoDash = code.Replace("-", "").ToLowerInvariant();
        Assert.True(PairingCode.Matches(code, lowerNoDash));
        Assert.True(PairingCode.Matches(code, $" {code} "));
        Assert.False(PairingCode.Matches(code, "AAAA-BBBB"));
        Assert.False(PairingCode.Matches(code, null));
    }

    [Fact]
    public void TcpClientService_ExponentialBackoff_GrowsAndCapsAt30Seconds()
    {
        var d1 = SyncBoard.Agent.TCP.TcpClientService.Backoff(1);
        var d3 = SyncBoard.Agent.TCP.TcpClientService.Backoff(3);
        var d10 = SyncBoard.Agent.TCP.TcpClientService.Backoff(10);

        Assert.InRange(d1.TotalSeconds, 0.79, 1.21);    // 1s ± 20% jitter
        Assert.InRange(d3.TotalSeconds, 3.19, 4.81);    // 4s ± 20% jitter
        Assert.InRange(d10.TotalSeconds, 23.9, 36.1);   // 30s cap ± 20% jitter
    }

    [Fact]
    public void SecretHasher_NewToken_ProducesUniqueUrlSafe256BitTokens()
    {
        var t1 = SecretHasher.NewToken();
        var t2 = SecretHasher.NewToken();

        Assert.NotEqual(t1, t2);
        Assert.Equal(43, t1.Length); // 32 bytes base64url without padding
        Assert.DoesNotContain('+', t1);
        Assert.DoesNotContain('/', t1);
        Assert.DoesNotContain('=', t1);
    }
}
