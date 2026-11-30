using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using DotNetReleaser.Configuration;
using DotNetReleaser.Helpers;
using DotNetReleaser.Runners;

namespace DotNetReleaser;

public partial class ReleaserApp
{
    private async Task<bool> BuildNuGetPackage(BuildInformation buildInfo)
    {
        if (!_config.NuGet.Publish) return true;

        try
        {
            _logger.LogStartGroup($"NuGet Packaging - {buildInfo.Version}");
            foreach (var projectPackageInfo in buildInfo.GetAllPackableProjects())
            {
                var nugetPackages = await BuildNuGetPackageImpl(buildInfo, projectPackageInfo);
                if (nugetPackages is null)
                {
                    Error("Failed to build nuget packages or no packages were found.");
                }
                else
                {
                    var buildPackageInfo = buildInfo.GetOrCreateBuildPackageInformation(projectPackageInfo);
                    foreach (var nugetPackage in nugetPackages)
                    {
                        Info($"NuGet Package built: {nugetPackage}");
                        buildPackageInfo.NuGetPackages.Add(nugetPackage);
                    }
                }
            }
        }
        finally
        {
            _logger.LogEndGroup();
        }


        return !HasErrors;
    }

    private async Task<List<string>?> BuildNuGetPackageImpl(BuildInformation buildInfo, ProjectPackageInfo projectPackageInfo)
    {
        Info($"Building NuGet Package - {projectPackageInfo.Name}");
        var restoreResult = await RunMSBuild(projectPackageInfo.ProjectFullPath, "Restore");
        if (restoreResult is null)
        {
            return null;
        }

        // Pack executables as global tools
        var properties = new Dictionary<string, object>();
        if (projectPackageInfo.OutputType != PackageOutputType.Library)
        {
            properties["PackAsTool"] = "true";
        }

        // Set a link back to GitHub release notes
        properties["PackageReleaseNotes"] = _config.GitHub.GetReleaseNotesUrl(buildInfo.Version);

        // We need to inject via props to support multi-targeting projects
        var outputs = await RunMSBuild(projectPackageInfo.ProjectFullPath, ReleaserConstants.DotNetReleaserPackAndGetNuGetPackOutput, properties, injectViaProps: true);
        if (outputs is null) return null;

        // Copy to artifacts
        var list = new List<string>();
        var files = CollectNuGetPackageOutputs(outputs.Select(x => x.EvaluatedInclude), projectPackageInfo);
        for (var i = 0; i < files.Count; i++)
        {
            var output = files[i];
            var dest = CopyToArtifacts(output);
            list.Add(dest);
        }

        return list.Count == 0 ? null : list;
    }

    internal static List<string> CollectNuGetPackageOutputs(IEnumerable<string> outputs, ProjectPackageInfo projectPackageInfo)
    {
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var packages = new List<string>();
        var packageDirectories = new HashSet<string>(pathComparer);

        foreach (var output in outputs)
        {
            if (!TryGetNuGetPackageOutput(output, projectPackageInfo, out var nugetPackage))
            {
                continue;
            }

            packages.Add(nugetPackage);

            var directory = Path.GetDirectoryName(nugetPackage);
            if (!string.IsNullOrEmpty(directory))
            {
                packageDirectories.Add(directory);
            }
        }

        foreach (var packageDirectory in packageDirectories)
        {
            if (!Directory.Exists(packageDirectory))
            {
                continue;
            }

            foreach (var packageExtension in new[] { ".nupkg", ".snupkg" })
            {
                foreach (var pattern in GetNuGetPackageSearchPatterns(projectPackageInfo, packageExtension))
                {
                    packages.AddRange(Directory.EnumerateFiles(packageDirectory, pattern));
                }
            }
        }

        return packages.Distinct(pathComparer).ToList();
    }

    private static bool TryGetNuGetPackageOutput(string output, ProjectPackageInfo projectPackageInfo, out string nugetPackage)
    {
        foreach (var nugetPackageExtension in new[] { ".nupkg", ".snupkg" })
        {
            if (!output.EndsWith(nugetPackageExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Workaround for https://github.com/adamralph/minver/issues/675
            if (!File.Exists(output))
            {
                var trailingVersion = $".1.0.0{nugetPackageExtension}";
                if (output.EndsWith(trailingVersion, StringComparison.OrdinalIgnoreCase))
                {
                    var expectedOutput = $"{output.Substring(0, output.Length - trailingVersion.Length)}.{projectPackageInfo.Version}{nugetPackageExtension}";
                    if (File.Exists(expectedOutput))
                    {
                        output = expectedOutput;
                    }
                }
            }

            nugetPackage = output;
            return true;
        }

        nugetPackage = string.Empty;
        return false;
    }

    private static IEnumerable<string> GetNuGetPackageSearchPatterns(ProjectPackageInfo projectPackageInfo, string packageExtension)
    {
        yield return $"{projectPackageInfo.Name}.{projectPackageInfo.Version}{packageExtension}";
        yield return $"{projectPackageInfo.Name}.*.{projectPackageInfo.Version}{packageExtension}";
    }

    private async Task<NuGetApiKeyProvider?> CreateNuGetTrustedPublishingApiKeyProvider()
    {
        if (!_config.NuGet.TrustedPublishing)
        {
            Error("Publishing to NuGet requires to pass --nuget-token, or configure `nuget.trusted_publishing = true` with `nuget.user`.");
            return null;
        }

        // The key is short-lived (1 hour) and the build, tests and packaging can take a long time before we publish.
        // The provider renews it when it gets old, right before pushing a package. Acquire a first one now to fail fast
        // if trusted publishing is not correctly configured.
        var provider = NuGetApiKeyProvider.FromAcquire(TryGetNuGetTrustedPublishingApiKey, NuGetApiKeyProvider.DefaultMaxKeyAge);
        return await provider.GetApiKeyAsync().ConfigureAwait(false) is null ? null : provider;
    }

    private async Task<string?> TryGetNuGetTrustedPublishingApiKey()
    {
        try
        {
            Info("Authenticating to NuGet with trusted publishing");
            using var httpClient = new HttpClient();
            var client = new NuGetTrustedPublishingClient(httpClient);
            var apiKey = await client.ExchangeForApiKeyAsync(_config.NuGet, "dotnet-releaser").ConfigureAwait(false);
            Info("Successfully exchanged GitHub OIDC token for a NuGet API key.");
            return apiKey;
        }
        catch (Exception ex)
        {
            Error($"Failed to authenticate to NuGet with trusted publishing. Reason: {ex.Message}");
            return null;
        }
    }

    internal static List<string> GetNuGetPushArguments(string fileName, NuGetPublisher nuget)
    {
        return
        [
            "push",
            fileName,
            "-s", nuget.Source,
            "--skip-duplicate",
            "--timeout", nuget.Timeout.ToString(CultureInfo.InvariantCulture)
        ];
    }

    private async Task PublishNuGet(List<string> nugetPackages, NuGetApiKeyProvider nugetApiKeyProvider)
    {
        if (!_config.NuGet.Publish) return;

        foreach (var nugetPackage in nugetPackages)
        {
            var fileName = Path.GetFileName(nugetPackage);

            // Get the key for each push so that a short-lived key is renewed during a long publication
            var nugetSecretKey = await nugetApiKeyProvider.GetApiKeyAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(nugetSecretKey))
            {
                Error($"Unable to get a NuGet API key to push {fileName}.");
                return;
            }

            GitHubActionHelper.MaskSecret(nugetSecretKey);

            Info($"Publishing NuGet {fileName}");
            try
            {
                var program = new DotNetRunner("nuget")
                {
                    WorkingDirectory = _config.ArtifactsFolder
                };
                program.Arguments.AddRange(GetNuGetPushArguments(fileName, _config.NuGet));
                program.EnvironmentVariables["NUGET_API_KEY"] = nugetSecretKey;
                program.EnvironmentVariables["NUGET_SYMBOL_API_KEY"] = nugetSecretKey;
                var result = await program.Run();
                if (result.HasErrors)
                {
                    Error(result.Output.Replace(nugetSecretKey, "**********"));
                }
                else
                {
                    Info(result.Output.Replace(nugetSecretKey, "**********"));
                }
            }
            catch (Exception ex)
            {
                var message = ex.Message.Replace(nugetSecretKey, "**********");
                Error($"Failing to push nuget package. Reason: {message}");
            }
        }
    }
}