using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace ContextRelay.Core.Tests.ToolWindows;

/// <summary>
/// Asserts the produced .vsix contains the in-proc options package payload and that the
/// post-build patched extension manifest exposes the VsPackage asset and all required
/// Community / Pro / Enterprise installation targets. These are the build-time guarantees
/// that keep Tools &gt; Options &gt; ContextRelay &gt; General visible inside Visual Studio.
/// Regression coverage for the loss of registration observed between PR #36 and PR #57.
/// </summary>
public sealed class InProcPackageVsixPackagingTests
{
    private const string VsxNamespace = "http://schemas.microsoft.com/developer/vsx-schema/2011";

    [Fact]
    public void HybridProjectReference_UsesPackageFrameworkWithoutGlobalFrameworkOverride()
    {
        var repositoryRoot = FindRepositoryRoot();
        var extensionProject = XDocument.Load(Path.Combine(
            repositoryRoot, "src", "ContextRelay.VSExtension", "ContextRelay.VSExtension.csproj"));
        var packageProject = XDocument.Load(Path.Combine(
            repositoryRoot, "src", "ContextRelay.VSExtension.Package", "ContextRelay.VSExtension.Package.csproj"));

        var packageFramework = packageProject.Root!
            .Elements("PropertyGroup")
            .Elements("TargetFramework")
            .Single()
            .Value;
        Assert.Equal("net48", packageFramework);

        var packageReference = extensionProject.Root!
            .Elements("ItemGroup")
            .Elements("ProjectReference")
            .Single(reference => reference.Attribute("Include")?.Value.EndsWith(
                "ContextRelay.VSExtension.Package.csproj",
                StringComparison.OrdinalIgnoreCase) == true);

        Assert.Null(packageReference.Attribute("SetTargetFramework"));
        Assert.Equal("TargetFramework", packageReference.Attribute("GlobalPropertiesToRemove")?.Value);
        Assert.Equal("true", packageReference.Attribute("SkipGetTargetFrameworkProperties")?.Value);
        Assert.Equal("false", packageReference.Element("ReferenceOutputAssembly")?.Value);
        Assert.Equal(string.Empty, packageReference.Element("IncludeOutputGroupsInVSIX")?.Value);
    }

    [Fact]
    public void BuiltVsix_RegistersBothLegacyOptionsPagesWithReadableNames()
    {
        var vsixPath = BuiltExtensionArtifactLocator.ResolveExtensionArtifactPath("ContextRelay.VSExtension.vsix");

        using var archive = ZipFile.OpenRead(vsixPath);
        var entry = archive.GetEntry("ContextRelay.VSExtension.Package.pkgdef");
        Assert.True(entry is not null, "Built VSIX is missing required entry 'ContextRelay.VSExtension.Package.pkgdef'.");

        string pkgdef;
        using (var stream = entry!.Open())
        using (var reader = new StreamReader(stream))
        {
            pkgdef = reader.ReadToEnd();
        }

        AssertOptionPageRegistration(pkgdef, "General");
        AssertOptionPageRegistration(pkgdef, "SharePoint Embedded");
    }

    [Fact]
    public void BuiltVsix_ContainsInProcPackagePayloadAndHybridManifest()
    {
        var vsixPath = BuiltExtensionArtifactLocator.ResolveExtensionArtifactPath("ContextRelay.VSExtension.vsix");

        using var archive = ZipFile.OpenRead(vsixPath);

        AssertEntryPresent(archive, "extension.vsixmanifest");
        AssertEntryPresent(archive, ".vsextension/extension.json");
        AssertEntryPresent(archive, ".vsextension/string-resources.json");
        AssertEntryPresent(archive, ".vsextension/ja/string-resources.json");
        AssertEntryPresent(archive, "ContextRelay.VSExtension.Package.dll");
        AssertEntryPresent(archive, "ja/ContextRelay.VSExtension.Package.resources.dll");
        AssertEntryPresent(archive, "ContextRelay.VSExtension.Package.pkgdef");
        AssertEntryPresent(archive, "Community.VisualStudio.Toolkit.dll");

        var extensionJsonEntry = archive.GetEntry(".vsextension/extension.json");
        Assert.NotNull(extensionJsonEntry);

        string extensionJson;
        using (var stream = extensionJsonEntry!.Open())
        using (var reader = new StreamReader(stream))
        {
            extensionJson = reader.ReadToEnd();
        }

        // Tokens must survive packaging so Visual Studio can resolve them for its UI language. The
        // packaged manifest tokens and both packaged language files must be the same set, because
        // Visual Studio reads these copies and not the source files.
        var tokens = ContextRelayResourceTokens.FindTokens(extensionJson);
        Assert.NotEmpty(tokens);
        var packagedEnglish = ContextRelayResourceTokens.ReadResourceMap(archive.GetEntry(".vsextension/string-resources.json")!);
        var packagedJapanese = ContextRelayResourceTokens.ReadResourceMap(archive.GetEntry(".vsextension/ja/string-resources.json")!);
        Assert.Equal(tokens, packagedEnglish.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Equal(tokens, packagedJapanese.Keys.OrderBy(key => key, StringComparer.Ordinal));

        var manifestEntry = archive.GetEntry("extension.vsixmanifest");
        Assert.NotNull(manifestEntry);

        XDocument manifest;
        using (var stream = manifestEntry!.Open())
        {
            manifest = XDocument.Load(stream);
        }

        var root = manifest.Root;
        Assert.NotNull(root);
        XNamespace ns = VsxNamespace;

        var identity = root!.Element(ns + "Metadata")?.Element(ns + "Identity");
        Assert.NotNull(identity);
        Assert.NotEqual("0.0.0.0", identity!.Attribute("Version")?.Value);

        var installation = root.Element(ns + "Installation");
        Assert.NotNull(installation);

        var extensionType = installation!.Attribute("ExtensionType")?.Value;
        Assert.Equal("VSSDK+VisualStudio.Extensibility", extensionType);

        var installationTargetIds = installation
            .Elements(ns + "InstallationTarget")
            .Select(e => e.Attribute("Id")?.Value)
            .Where(v => v is not null)
            .Select(v => v!)
            .ToArray();

        Assert.Contains("Microsoft.VisualStudio.Community", installationTargetIds);
        Assert.Contains("Microsoft.VisualStudio.Pro", installationTargetIds);
        Assert.Contains("Microsoft.VisualStudio.Enterprise", installationTargetIds);

        var assets = root.Element(ns + "Assets")?.Elements(ns + "Asset").ToArray() ?? Array.Empty<XElement>();
        var vsPackageAsset = assets.SingleOrDefault(a => a.Attribute("Type")?.Value == "Microsoft.VisualStudio.VsPackage");
        Assert.True(vsPackageAsset is not null, "VsPackage asset is missing from the patched extension.vsixmanifest.");
        Assert.Equal("ContextRelay.VSExtension.Package.pkgdef", vsPackageAsset!.Attribute("Path")?.Value);
        Assert.Contains(
            assets,
            a => a.Attribute("Type")?.Value == "Microsoft.VisualStudio.Assembly"
                 && a.Attribute("Path")?.Value == "ContextRelay.VSExtension.Package.dll");
        Assert.Contains(
            assets,
            a => a.Attribute("Type")?.Value == "Microsoft.VisualStudio.Assembly"
                 && a.Attribute("Path")?.Value == "Community.VisualStudio.Toolkit.dll");

        var manifestXml = manifest.ToString();
        Assert.DoesNotContain("%CurrentProject%", manifestXml, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltVsix_ContainsNoDevelopmentMcpConfiguration()
    {
        var vsixPath = BuiltExtensionArtifactLocator.ResolveExtensionArtifactPath("ContextRelay.VSExtension.vsix");

        using var archive = ZipFile.OpenRead(vsixPath);

        // The SharePoint Embedded MCP server only assists development; the extension must not ship or depend on it.
        var offending = archive.Entries
            .Select(entry => entry.FullName)
            .Where(name => Regex.IsMatch(name, @"(^|/)\.?mcp\.json$|spe-mcp|(^|/)\.(codex|vscode|spe-mcp)/", RegexOptions.IgnoreCase))
            .ToArray();
        Assert.Empty(offending);
    }

    [Fact]
    public void BuiltVsix_ShipsMarkdigForTheOutOfProcessExtensionOnly()
    {
        var vsixPath = BuiltExtensionArtifactLocator.ResolveExtensionArtifactPath("ContextRelay.VSExtension.vsix");

        using var archive = ZipFile.OpenRead(vsixPath);

        Assert.Single(archive.Entries, entry => entry.Name.Equals("Markdig.dll", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Markdig", ReadAssemblyReferences(archive, "ContextRelay.VSExtension.dll"));
        // The in-proc package loads into devenv, so neither it nor the shared Core assembly may pull Markdig in.
        Assert.DoesNotContain("Markdig", ReadAssemblyReferences(archive, "ContextRelay.VSExtension.Package.dll"));
        Assert.DoesNotContain("Markdig", ReadAssemblyReferences(archive, "ContextRelay.Core.dll"));
    }

    private static string[] ReadAssemblyReferences(ZipArchive archive, string entryName)
    {
        var entry = archive.GetEntry(entryName);
        Assert.True(entry is not null, $"Built VSIX is missing required entry '{entryName}'.");

        using var buffer = new MemoryStream();
        using (var stream = entry!.Open())
        {
            stream.CopyTo(buffer);
        }

        buffer.Position = 0;
        using var portableExecutable = new PEReader(buffer);
        var metadata = portableExecutable.GetMetadataReader();
        return metadata.AssemblyReferences
            .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
            .ToArray();
    }

    /// <summary>
    /// Asserts the packaged ContextRelay.VisualStudioLanguage brokered service is proffered with an
    /// audience that an out-of-process VisualStudio.Extensibility client can actually reach. That
    /// client requests the service as "Local, PublicSdk"; if the audience regresses to Local alone,
    /// Visual Studio declines the request with ServiceAudienceMismatch and automatic UI language
    /// silently falls back to English no matter what the Visual Studio display language is set to.
    /// Regression coverage for Issue #200.
    /// </summary>
    [Fact]
    public void BuiltVsix_BrokeredServiceAudienceIncludesPublicSdk()
    {
        const int Local = 0x3;
        const int PublicSdk = 0x10000000;

        var vsixPath = BuiltExtensionArtifactLocator.ResolveExtensionArtifactPath("ContextRelay.VSExtension.vsix");

        using var archive = ZipFile.OpenRead(vsixPath);
        var entry = archive.GetEntry("ContextRelay.VSExtension.Package.pkgdef");
        Assert.True(entry is not null, "Built VSIX is missing required entry 'ContextRelay.VSExtension.Package.pkgdef'.");

        string pkgdef;
        using (var stream = entry!.Open())
        using (var reader = new StreamReader(stream))
        {
            pkgdef = reader.ReadToEnd();
        }

        var match = Regex.Match(
            pkgdef,
            @"\[\$RootKey\$\\BrokeredServices\\ContextRelay\.VisualStudioLanguage\\1\.0\](?:\r?\n[^\[]*)*?""audience""=dword:([0-9a-fA-F]+)");
        Assert.True(match.Success, "Packaged pkgdef is missing the ContextRelay.VisualStudioLanguage brokered service audience entry.");

        var audience = Convert.ToInt32(match.Groups[1].Value, 16);
        Assert.True((audience & Local) == Local, $"Brokered service audience 0x{audience:X} must still include Local (0x{Local:X}).");
        Assert.True(
            (audience & PublicSdk) == PublicSdk,
            $"Brokered service audience 0x{audience:X} must include PublicSdk (0x{PublicSdk:X}); otherwise the out-of-process tool window is declined with ServiceAudienceMismatch and automatic UI language always falls back to English.");
    }

    private static void AssertEntryPresent(ZipArchive archive, string entryName)
    {
        var entry = archive.GetEntry(entryName);
        Assert.True(entry is not null, $"Built VSIX is missing required entry '{entryName}'.");
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "ContextRelayVS.sln")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private static void AssertOptionPageRegistration(string pkgdef, string pageName)
    {
        var escapedPageName = Regex.Escape(pageName);
        var section = Regex.Match(
            pkgdef,
            @"(?ms)^\[\$RootKey\$\\ToolsOptionsPages\\ContextRelay\\" + escapedPageName + @"\]\r?\n(.*?)(?=^\[|\z)");

        Assert.True(section.Success, $"Packaged pkgdef is missing the ContextRelay\\{pageName} options page registration.");
        Assert.Matches(new Regex(@"(?m)^@=""" + escapedPageName + @"""(?=\r?$)"), section.Groups[1].Value);
        Assert.Matches(new Regex(@"(?m)^""IsInUnifiedSettings""=dword:00000000(?=\r?$)"), section.Groups[1].Value);
    }
}
