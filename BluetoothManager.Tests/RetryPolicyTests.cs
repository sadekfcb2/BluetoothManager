using BluetoothManager.Core.Models;
using Xunit;

namespace BluetoothManager.Tests;

public sealed class RetryPolicyTests
{
    [Fact]
    public void CalculateDelay_FollowsExponentialBackoffAndRespectsCap()
    {
        var policy = new RetryPolicyConfig
        {
            InitialDelaySeconds = 5,
            BackoffMultiplier = 2.0,
            MaxDelaySeconds = 30,
            MaxRetryCount = 6
        };

        Assert.Equal(TimeSpan.Zero, policy.CalculateDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(5), policy.CalculateDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(10), policy.CalculateDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(20), policy.CalculateDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.CalculateDelay(4));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.CalculateDelay(5));
    }

    [Fact]
    public void Sanitize_ClampsInvalidOutOfRangeValues()
    {
        var bad = new RetryPolicyConfig
        {
            InitialDelaySeconds = -10,
            BackoffMultiplier = 0.2,
            MaxDelaySeconds = 1,
            MaxRetryCount = 999,
            ConnectionTimeoutSeconds = 0,
            MaxConcurrentAttempts = 0
        };

        var sanitized = bad.Sanitize();

        Assert.Equal(1, sanitized.InitialDelaySeconds);
        Assert.Equal(1.0, sanitized.BackoffMultiplier);
        Assert.True(sanitized.MaxDelaySeconds >= sanitized.InitialDelaySeconds);
        Assert.Equal(50, sanitized.MaxRetryCount);
        Assert.Equal(3, sanitized.ConnectionTimeoutSeconds);
        Assert.Equal(1, sanitized.MaxConcurrentAttempts);
    }
}
