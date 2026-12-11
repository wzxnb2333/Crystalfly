using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Crystalfly.Core.Catalog;

namespace Crystalfly.Core.Tests.Architecture;

public sealed partial class RepositoryConventionsTests
{
    private static readonly string[] ForbiddenDiContainers =
    [
        "Microsoft.Extensions.DependencyInjection",
        "Autofac",
        "DryIoc",
        "Lamar",
        "Ninject",
        "SimpleInjector"
    ];

    [Fact]
    public void Module_dependencies_stay_unidirectional_and_avoid_di_containers_and_legacy_packages()
    {
        var root = FindRepositoryRoot();

        AssertProjectReferencesExclude(
            Path.Combine(root, "src", "Crystalfly.Core", "Crystalfly.Core.csproj"),
            ["Avalonia", "SteamKit2", "Sentry", "Crystalfly.App", "Crystalfly.Steam", "Crystalfly.Updater"]);

        AssertProjectReferencesExclude(
            Path.Combine(root, "src", "Crystalfly.Steam", "Crystalfly.Steam.csproj"),
            ["Avalonia", "Sentry", "Crystalfly.App", "Crystalfly.Core", "Crystalfly.Updater"]);

        AssertProjectReferencesExclude(
            Path.Combine(root, "src", "Crystalfly.Updater", "Crystalfly.Updater.csproj"),
            ["Avalonia", "Sentry", "SteamKit2", "Crystalfly.App", "Crystalfly.Core", "Crystalfly.Steam"]);

        foreach (var csproj in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            AssertProjectReferencesExclude(csproj, [.. ForbiddenDiContainers, "LucideAvalonia"]);
        }

        var packagesProps = XDocument.Load(Path.Combine(root, "Directory.Packages.props"));
        var packageIds = packagesProps.Descendants("PackageVersion")
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();

        Assert.DoesNotContain(packageIds, id => string.Equals(id, "LucideAvalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(packageIds, id => ForbiddenDiContainers.Any(forbidden =>
            id!.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Build_configuration_enforces_nullable_implicit_usings_warnings_as_errors_and_code_style()
    {
        var root = FindRepositoryRoot();
        var props = XDocument.Load(Path.Combine(root, "Directory.Build.props"));

        Assert.Equal("enable", props.Descendants("Nullable").Single().Value.Trim());
        Assert.Equal("enable", props.Descendants("ImplicitUsings").Single().Value.Trim());
        Assert.Equal("true", props.Descendants("TreatWarningsAsErrors").Single().Value.Trim());
        Assert.Equal("true", props.Descendants("EnforceCodeStyleInBuild").Single().Value.Trim());

        var editorConfig = File.ReadAllText(Path.Combine(root, ".editorconfig"));
        Assert.Contains("csharp_style_namespace_declarations = file_scoped:error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("dotnet_diagnostic.CA2016.severity = error", editorConfig, StringComparison.Ordinal);
        Assert.Contains("indent_size = 4", editorConfig, StringComparison.Ordinal);
    }

    [Fact]
    public void Core_async_methods_use_Async_suffix()
    {
        var violations = FindAsyncSuffixViolations(typeof(EmbeddedCatalog).Assembly);
        Assert.Empty(violations);
    }

    [Fact]
    public void Tracked_repository_files_exclude_secrets_build_outputs_and_user_saves()
    {
        var root = FindRepositoryRoot();
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git")))
        {
            return;
        }

        var trackedFiles = ListTrackedFiles(root);
        Assert.NotEmpty(trackedFiles);

        var forbidden = new List<string>();
        foreach (var path in trackedFiles)
        {
            var normalized = path.Replace('\\', '/');
            var fileName = Path.GetFileName(normalized);
            if (normalized.StartsWith("artifacts/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("Data/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "portable.flag", StringComparison.OrdinalIgnoreCase)
                || (fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(normalized, "services/preset-share/.env.example", StringComparison.OrdinalIgnoreCase))
                || (!normalized.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)
                    && SaveSlotFileRegex().IsMatch(fileName)))
            {
                forbidden.Add(normalized);
            }
        }

        Assert.Empty(forbidden);
    }

    [Fact]
    public void Active_markdown_documents_have_no_broken_relative_links()
    {
        var root = FindRepositoryRoot();
        string[] activeDocs =
        [
            "AGENTS.md",
            "README.md",
            "README.en.md",
            "docs/user-guide.zh-CN.md",
            "docs/user-guide.en.md",
            "docs/error-reporting.md"
        ];

        var brokenLinks = new List<string>();
        foreach (var relativeDoc in activeDocs)
        {
            var fullDocPath = Path.Combine(root, relativeDoc.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullDocPath))
            {
                continue;
            }

            var docDir = Path.GetDirectoryName(fullDocPath)!;
            var content = File.ReadAllText(fullDocPath);
            foreach (Match match in MarkdownLinkRegex().Matches(content))
            {
                var rawTarget = match.Groups[1].Value.Trim();
                if (string.IsNullOrEmpty(rawTarget)
                    || rawTarget.StartsWith('#')
                    || rawTarget.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || rawTarget.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || rawTarget.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                    || rawTarget.StartsWith("crystalfly://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var pathPart = rawTarget.Split('#', 2)[0];
                if (string.IsNullOrEmpty(pathPart))
                {
                    continue;
                }

                var resolved = Path.GetFullPath(Path.Combine(docDir, pathPart.Replace('/', Path.DirectorySeparatorChar)));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    brokenLinks.Add($"{relativeDoc} -> {rawTarget}");
                }
            }
        }

        Assert.Empty(brokenLinks);
    }

    [Fact]
    public void Tracked_source_scripts_and_active_docs_do_not_hardcode_machine_local_paths()
    {
        var root = FindRepositoryRoot();
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git")))
        {
            return;
        }

        var trackedFiles = ListTrackedFiles(root);
        var violations = new List<string>();
        foreach (var path in trackedFiles)
        {
            var normalized = path.Replace('\\', '/');
            var inScope = normalized.StartsWith("src/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("tools/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("installer/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "AGENTS.md", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "README.md", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "README.en.md", StringComparison.OrdinalIgnoreCase)
                || (normalized.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
                    && !normalized.StartsWith("docs/releases/", StringComparison.OrdinalIgnoreCase)
                    && normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
            if (!inScope || string.Equals(normalized, "scripts/test-build-and-install.ps1", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fullPath = Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath))
            {
                continue;
            }

            var text = File.ReadAllText(fullPath);
            if (MachineLocalPathRegex().IsMatch(text))
            {
                violations.Add(normalized);
            }
        }

        Assert.Empty(violations);
    }

    private static void AssertProjectReferencesExclude(string csprojPath, string[] forbiddenPrefixes)
    {
        var doc = XDocument.Load(csprojPath);
        var refs = doc.Descendants("ProjectReference")
            .Concat(doc.Descendants("PackageReference"))
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();

        var projectName = Path.GetFileName(csprojPath);
        foreach (var reference in refs)
        {
            foreach (var forbidden in forbiddenPrefixes)
            {
                var matchesPackage = string.Equals(reference, forbidden, StringComparison.OrdinalIgnoreCase)
                    || reference!.StartsWith(forbidden + ".", StringComparison.OrdinalIgnoreCase);
                var matchesProject = reference!.Replace('\\', '/')
                    .Contains($"/{forbidden}.csproj", StringComparison.OrdinalIgnoreCase);
                Assert.False(matchesPackage || matchesProject, $"{projectName} must not reference '{reference}'.");
            }
        }
    }

    private static List<string> FindAsyncSuffixViolations(Assembly assembly)
    {
        var violations = new List<string>();
        foreach (var type in assembly.GetTypes())
        {
            if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                continue;
            }

            var interfaceMethods = new HashSet<MethodInfo>();
            if (!type.IsInterface)
            {
                foreach (var iface in type.GetInterfaces())
                {
                    var map = type.GetInterfaceMap(iface);
                    foreach (var target in map.TargetMethods)
                    {
                        interfaceMethods.Add(target);
                    }
                }
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var method in type.GetMethods(flags))
            {
                if (method.IsSpecialName
                    || method.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
                    || !method.IsDefined(typeof(AsyncStateMachineAttribute), inherit: false))
                {
                    continue;
                }

                if (string.Equals(method.Name, "Main", StringComparison.Ordinal)
                    || method.Name.StartsWith("<", StringComparison.Ordinal)
                    || interfaceMethods.Contains(method)
                    || !Equals(method.GetBaseDefinition(), method))
                {
                    continue;
                }

                var returnType = method.ReturnType;
                var returnsAwaitable = returnType == typeof(Task)
                    || returnType == typeof(ValueTask)
                    || (returnType.IsGenericType && (returnType.GetGenericTypeDefinition() == typeof(Task<>)
                        || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)));

                if (returnsAwaitable && !method.Name.EndsWith("Async", StringComparison.Ordinal))
                {
                    violations.Add($"{type.FullName}.{method.Name}");
                }
            }
        }

        return violations;
    }

    private static string[] ListTrackedFiles(string root)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "git",
            Arguments = "-c core.quotePath=false ls-files",
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start git ls-files.");

        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Crystalfly.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Crystalfly.slnx above test base directory.");
    }

    [GeneratedRegex(@"^user[1-4]\.dat(?:\.bak\d*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SaveSlotFileRegex();

    [GeneratedRegex(@"\]\(([^)\s]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"(?i)(?:D:\\Program Files\\Crystalfly|E:\\AI_subjects\\|C:\\Users\\Administrator)", RegexOptions.CultureInvariant)]
    private static partial Regex MachineLocalPathRegex();
}
