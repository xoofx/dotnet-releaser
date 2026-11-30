using DotNetReleaser.Configuration;
using NUnit.Framework;

namespace DotNetReleaser.Tests;

public class NuGetPushArgumentsTests
{
    [Test]
    public void PushUsesDefaultTimeoutOf900Seconds()
    {
        var arguments = ReleaserApp.GetNuGetPushArguments("Hello.1.0.0.nupkg", new NuGetPublisher());

        Assert.That(arguments, Is.EqualTo(new[]
        {
            "push", "Hello.1.0.0.nupkg", "-s", "https://api.nuget.org/v3/index.json", "--skip-duplicate", "--timeout", "900"
        }));
    }

    [Test]
    public void PushUsesConfiguredTimeout()
    {
        var arguments = ReleaserApp.GetNuGetPushArguments("Hello.1.0.0.nupkg", new NuGetPublisher { Timeout = 1800 });

        Assert.That(arguments, Does.Contain("--timeout").And.Contain("1800"));
    }
}
