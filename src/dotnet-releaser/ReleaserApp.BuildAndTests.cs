using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Threading.Tasks;
using DotNetReleaser.Configuration;
using DotNetReleaser.Coverage;
using DotNetReleaser.Logging;
using DotNetReleaser.Runners;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace DotNetReleaser;

public partial class ReleaserApp
{
    private List<AssemblyCoverage> _assemblyCoverages;

    private async Task<bool> BuildAndTest(IDevHosting? devHosting, BuildInformation buildInfo)
    {
        // Build
        _logger.LogStartGroup("Building");
        foreach (var projectPackageInfoCollection in buildInfo.ProjectPackageInfoCollections)
        {
            if (!string.IsNullOrEmpty(projectPackageInfoCollection.SolutionFile))
            {
                if (!await Build(projectPackageInfoCollection.SolutionFile, false))
                {
                    return false;
                }

                // The solution build does not pass the test properties (see GetBuildProperties) to the test projects
                if (_config.Test.Enable)
                {
                    foreach (var projectPackageInfo in
                             projectPackageInfoCollection.Packages.Where(x => x.IsTestProject))
                    {
                        if (!await Build(projectPackageInfo.ProjectFullPath, isTestProject: true))
                        {
                            return false;
                        }

                    }
                }
            }
            else
            {
                foreach (var projectPackageInfo in projectPackageInfoCollection.Packages)
                {
                    if (!await Build(projectPackageInfo.ProjectFullPath, isTestProject: projectPackageInfo.IsTestProject))
                    {
                        return false;
                    }
                }

            }
        }
        _logger.LogEndGroup();

        // Test
        if (_config.Test.Enable)
        {
            bool groupLogged = false;
            foreach (var projectPackageInfoCollection in buildInfo.ProjectPackageInfoCollections)
            {
                foreach (var projectPackageInfo in projectPackageInfoCollection.Packages.Where(x => x.IsTestProject))
                {
                    if (!groupLogged)
                    {
                        _logger.LogStartGroup("Testing");
                        groupLogged = true;
                    }
                    if (!await Test(projectPackageInfo))
                    {
                        return false;
                    }
                }
            }

            if (groupLogged)
            {
                if (_config.Coverage.Enable)
                {
                    var lineCoverageResult = LoadAndDisplayCoverageResults();

                    // Publish badge if requested
                    if (devHosting is not null && lineCoverageResult.HasValue)
                    {
                        await PublishCoverageToGist(devHosting, buildInfo, lineCoverageResult.Value);
                    }
                }

                _logger.LogEndGroup();
            }
        }

        return !HasErrors;
    }

    private void LoadCoverageResults()
    {
        var coverageFolder = GetCoverageFolder();
        _assemblyCoverages = new List<AssemblyCoverage>();
        foreach (var file in Directory.EnumerateFiles(coverageFolder, "coverage.json", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read);
            
            var list  = CoverletJsonParser.Parse(stream);
            var merge = list.Count > 0;
            _assemblyCoverages.AddRange(list);
            if (merge)
            {
                _assemblyCoverages = AssemblyCoverage.Merge(_assemblyCoverages).ToList();
            }
        }
    }

    private static string FormatRate(HitCoverage rate)
    {
        return Math.Round(rate.Rate * 100, 2, MidpointRounding.AwayFromZero).ToString("##.00") + "%";
    }

    private HitCoverage? LoadAndDisplayCoverageResults()
    {
        LoadCoverageResults();
        if (_assemblyCoverages.Count == 0)
        {
            return null;
        }

        var table = new Table()
            .AddHeader(" ")
            .AddHeader("Project")
            .AddHeader("Line")
            .AddHeader("Branch")
            .AddHeader("Method");
        table.Style(_tableBorder);

        var rows = Enumerable.Repeat((object)string.Empty, table.HeaderCells.Count).ToList();
        HitCoverage totalLineRate = default;
        HitCoverage totalBranchRate = default;
        HitCoverage totalMethodRate = default;
        foreach (var assemblyCoverage in _assemblyCoverages)
        {
            totalLineRate += assemblyCoverage.LineRate;
            totalBranchRate += assemblyCoverage.BranchRate;
            totalMethodRate += assemblyCoverage.MethodRate;
            var lineRate = FormatRate(assemblyCoverage.LineRate);
            var branchRate = FormatRate(assemblyCoverage.BranchRate);
            var methodRate = FormatRate(assemblyCoverage.MethodRate);
            rows[1] = assemblyCoverage.Name;
            rows[2] = lineRate;
            rows[3] = branchRate;
            rows[4] = methodRate;
            table.AddRow(rows.Select(x => x is Visual r ? r : new TextBlock(x.ToString() ?? string.Empty)).ToArray());
        }

        table.AddRow(["Total", " ", FormatRate(totalLineRate), FormatRate(totalBranchRate), FormatRate(totalMethodRate)]);
        _logger.InfoMarkup("Coverage Results:", table);

        return totalLineRate;
    }

    internal static Dictionary<string, object> GetBuildProperties(ReleaserConfiguration config, bool isTestProject, out string context)
    {
        var properties = new Dictionary<string, object>();
        context = string.Empty;
        if (!config.Test.Enable || !isTestProject)
        {
            return properties;
        }

        // dotnet-releaser.targets adds GitHubActionsTestLogger (passed to `dotnet test --logger`) and the coverage package
        // only to test projects. The restore does not import the props of packages, so a project that gets IsTestProject
        // from Microsoft.NET.Test.Sdk is not a test project there unless the property is passed.
        properties["IsTestProject"] = "true";
        context = " tests";
        if (config.Coverage.Enable)
        {
            properties["DotNetReleaserCoverage"] = "true";
            properties["DotNetReleaserCoveragePackage"] = config.Coverage.Package;
            properties["DotNetReleaserCoverageVersion"] = config.Coverage.Version;
            context = " tests with coverage";
        }

        return properties;
    }

    private async Task<bool> Build(string projectFile, bool isTestProject)
    {
        var properties = GetBuildProperties(_config, isTestProject, out var context);

        Info($"Restoring{context} `{projectFile}`");
        var results = await RunMSBuild(projectFile, "Restore", properties);
        if (results is null) return false;

        if (_config.MSBuild.BuildDebug)
        {
            Info($"Building{context} `{projectFile}` - Configuration = {_config.MSBuild.ConfigurationDebug}");
            results = await RunMSBuild(projectFile, "Build", properties, buildDebug: true);
            if (results is null) return false;
        }

        Info($"Building{context} `{projectFile}` - Configuration = {_config.MSBuild.Configuration}");
        results = await RunMSBuild(projectFile, "Build", properties);
        if (results is null) return false;

        if (isTestProject && _config.Test.Enable && _config.Test.Runs.Count > 0)
        {
            var builtConfigurations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                _config.MSBuild.Configuration
            };
            if (_config.MSBuild.BuildDebug)
            {
                builtConfigurations.Add(_config.MSBuild.ConfigurationDebug);
            }

            foreach (var run in _config.Test.Runs)
            {
                var configuration = GetTestConfiguration(run);
                if (!builtConfigurations.Add(configuration))
                {
                    continue;
                }

                Info($"Building{context} `{projectFile}` - Configuration = {configuration}");
                results = await RunMSBuild(projectFile, "Build", properties, configuration: configuration);
                if (results is null) return false;
            }
        }
        
        return true;
    }

    private async Task<bool> Test(ProjectPackageInfo packageInfo)
    {
        if (_config.MSBuild.BuildDebug && _config.Test.RunTestsForDebug)
        {
            Info($"Running Tests for `{packageInfo.ProjectFullPath}` - Configuration = {_config.MSBuild.ConfigurationDebug}");
            if (!await RunTest(packageInfo, _config.MSBuild.ConfigurationDebug)) return false;
        }

        if (_config.Test.RunTests)
        {
            Info($"Running Tests for `{packageInfo.ProjectFullPath}` - Configuration = {_config.MSBuild.Configuration}");
            if (!await RunTest(packageInfo, _config.MSBuild.Configuration)) return false;
        }

        for (var index = 0; index < _config.Test.Runs.Count; index++)
        {
            var run = _config.Test.Runs[index];
            var configuration = GetTestConfiguration(run);
            var name = GetTestRunDisplayName(run, index);
            Info($"Running Tests for `{packageInfo.ProjectFullPath}` - Run = {name} - Configuration = {configuration}");
            if (!await RunTest(packageInfo, configuration, run)) return false;
        }

        return true;
    }

    internal static string GetTestRunDisplayName(TestRunConfiguration run, int index)
    {
        return string.IsNullOrWhiteSpace(run.Name) ? $"Custom run #{index + 1}" : run.Name.Trim();
    }

    private string GetTestConfiguration(TestRunConfiguration run)
    {
        return string.IsNullOrWhiteSpace(run.Configuration) ? _config.MSBuild.Configuration : run.Configuration;
    }

    private string GetCoverageFolder()
    {
        return Path.Combine(_config.ArtifactsFolder, "coverage");
    }

    private string EnsureCoverageFolder()
    {
        var coverageFolder = GetCoverageFolder();
        if (!Directory.Exists(coverageFolder))
        {
            Directory.CreateDirectory(coverageFolder);
        }

        return coverageFolder;
    }

    private async Task<bool> RunTest(ProjectPackageInfo packageInfo, string configuration, TestRunConfiguration? run = null)
    {
        var runner = new DotNetRunner("test");
        runner.Arguments.Add("--no-restore"); // Because we ran it just before
        runner.Arguments.Add("--no-build"); // Because we ran it just before

        // GitHubActionsTestLogger is automatic on MTP
        if (!packageInfo.IsTestingPlatformApplication)
        {
            runner.Arguments.Add("--logger");
            runner.Arguments.Add("GitHubActions");
        }

        runner.Arguments.Add("--configuration");
        runner.Arguments.Add($"{configuration}");

        if (packageInfo.IsTestingPlatformApplication)
        {
            runner.Arguments.Add("--project");
        }

        runner.Arguments.Add(packageInfo.ProjectFullPath);

        if (run is not null)
        {
            ApplyTestRunConfiguration(runner, run);
        }

        if (_config.Coverage.Enable)
        {
            var coverageFolder = EnsureCoverageFolder();
            if (packageInfo.IsTestingPlatformApplication)
            {
                Warn($"Code coverage is not yet supported for Testing Platform Application projects. Skipping coverage for `{packageInfo.ProjectFullPath}`.");
            }
            else
            {
                runner.Arguments.Add("--results-directory");
                runner.Arguments.Add(coverageFolder);
                runner.Arguments.Add("--collect");
                runner.Arguments.Add($"XPlat Code Coverage");
                // TBD doesn't work
                //runner.Arguments.Add("--test-adapter-path");
                //runner.Arguments.Add(@"C:\Users\alexa\.nuget\packages\coverlet.collector\3.1.2\build\netstandard1.0");

                runner.Arguments.Add("--");
                AddCoverageSetting(runner.Arguments, "Format", _config.Coverage.Format);
                AddCoverageSetting(runner.Arguments, "Include", _config.Coverage.Include);
                AddCoverageSetting(runner.Arguments, "IncludeDirectory", _config.Coverage.IncludeDirectory);
                AddCoverageSetting(runner.Arguments, "Exclude", _config.Coverage.Exclude);
                AddCoverageSetting(runner.Arguments, "ExcludeByFile", _config.Coverage.ExcludeByFile);
                AddCoverageSetting(runner.Arguments, "DeterministicReport", _config.Coverage.DeterministicReport);
                AddCoverageSetting(runner.Arguments, "SingleHit", _config.Coverage.SingleHit);
                AddCoverageSetting(runner.Arguments, "DoesNotReturnAttribute", _config.Coverage.DoesNotReturnAttribute);
                AddCoverageSetting(runner.Arguments, "IncludeTestAssembly", _config.Coverage.IncludeTestAssembly);
                AddCoverageSetting(runner.Arguments, "SkipAutoProps", _config.Coverage.SkipAutoProps);
                AddCoverageSetting(runner.Arguments, "SourceLink", _config.Coverage.SourceLink);
            }
        }

        runner.LogStandardOutput = Info;
        runner.LogStandardError = Error;
        
        var result = await runner.Run();
        return !result.HasErrors;
    }

    internal static void ApplyTestRunConfiguration(DotNetRunner runner, TestRunConfiguration run)
    {
        if (!string.IsNullOrWhiteSpace(run.Settings))
        {
            runner.Arguments.Add("--settings");
            runner.Arguments.Add(run.Settings);
        }

        runner.Arguments.AddRange(run.Arguments);

        foreach (var property in run.Properties)
        {
            runner.Properties[property.Key] = property.Value;
        }

        foreach (var environmentVariable in run.EnvironmentVariables)
        {
            runner.EnvironmentVariables[environmentVariable.Key] = environmentVariable.Value;
        }
    }

    const string CoveragePropertyPrefix = "DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.";

    private void AddCoverageSetting(List<string> arguments, string name, bool value)
    {
        arguments.Add($"{CoveragePropertyPrefix}{name}={(value?"true":"false")}");
    }
    private void AddCoverageSetting(List<string> arguments, string name, List<string> value)
    {
        if (value.Count > 0)
        {
            arguments.Add($"{CoveragePropertyPrefix}{name}={string.Join(",", value)}");
        }
    }
}
