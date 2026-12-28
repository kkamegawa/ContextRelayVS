using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace ContextRelay.Core.Tests.Tooling;

/// <summary>
/// Keeps every development client on the same pinned, read-only SharePoint Embedded MCP server.
/// </summary>
public sealed class SpeMcpConfigurationTests
{
    private const string Package = "@microsoft/spe-mcp@0.2.0-alpha.4";

    private static readonly string[] ServerArguments = { "start", "--read-only", "--tools", "readOnly" };

    [Fact]
    public void VsCodeConfiguration_StartsThePinnedReadOnlyServerWithItsOwnStateDirectory()
    {
        var server = ReadJsonServer(Path.Combine(".vscode", "mcp.json"), "servers");

        Assert.Equal("npx", server.GetProperty("command").GetString());
        Assert.Equal(new[] { "--yes", Package }.Concat(ServerArguments), ReadStrings(server.GetProperty("args")));
        Assert.Equal("~/.spe-mcp/contextrelayvs-vscode", server.GetProperty("env").GetProperty("SPE_DATA_DIR").GetString());
    }

    [Fact]
    public void CodexConfiguration_StartsThePinnedReadOnlyServerWithItsOwnStateDirectory()
    {
        var config = Read(Path.Combine(".codex", "config.toml"));
        var arguments = Regex.Match(config, @"(?m)^args\s*=\s*\[(.*)\]\s*$");

        Assert.True(arguments.Success, "The Codex configuration has no args line.");
        Assert.Equal(
            new[] { "--yes", Package }.Concat(ServerArguments),
            Regex.Matches(arguments.Groups[1].Value, "\"([^\"]*)\"").Select(match => match.Groups[1].Value));
        Assert.Contains("\"~/.spe-mcp/contextrelayvs-codex\"", config, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedConfiguration_UsesTheLauncherInsteadOfASharedStateDirectory()
    {
        var server = ReadJsonServer(".mcp.json", "mcpServers");

        Assert.Equal("node", server.GetProperty("command").GetString());
        Assert.Equal(new[] { "scripts/spe-mcp.cjs" }, ReadStrings(server.GetProperty("args")));
        var environment = server.GetProperty("env");
        var profile = Assert.Single(environment.EnumerateObject());
        Assert.Equal("AZURE_CONFIG_DIR", profile.Name);
        Assert.Equal("${AZURE_CONFIG_DIR:-}", profile.Value.GetString());
    }

    [Fact]
    public void Launcher_PinsTheSameReadOnlyServerAndSeparatesClientState()
    {
        var launcher = Read(Path.Combine("scripts", "spe-mcp.cjs"));

        Assert.Contains($"'{Package}'", launcher, StringComparison.Ordinal);
        Assert.Contains("['start', '--read-only', '--tools', 'readOnly']", launcher, StringComparison.Ordinal);
        Assert.Contains("contextrelayvs-", launcher, StringComparison.Ordinal);
        Assert.Contains("'claude-code'", launcher, StringComparison.Ordinal);
        Assert.Contains("'copilot-cli'", launcher, StringComparison.Ordinal);
    }

    [Fact]
    public void GitIgnore_TracksTheCodexConfigurationAndIgnoresServerState()
    {
        var lines = Read(".gitignore").Split('\n').Select(line => line.Trim()).ToArray();

        Assert.Contains(".codex/*", lines);
        Assert.Contains("!.codex/config.toml", lines);
        Assert.DoesNotContain(".codex/", lines);
        Assert.Contains(".spe-mcp/", lines);
        Assert.Contains("~/", lines);
    }

    private static JsonElement ReadJsonServer(string relativePath, string rootKey)
    {
        using var document = JsonDocument.Parse(Read(relativePath));
        var servers = document.RootElement.GetProperty(rootKey);
        Assert.Equal(new[] { "spe" }, servers.EnumerateObject().Select(property => property.Name));
        return servers.GetProperty("spe").Clone();
    }

    private static IEnumerable<string?> ReadStrings(JsonElement array) => array.EnumerateArray().Select(item => item.GetString()).ToArray();

    private static string Read(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "ContextRelayVS.sln")))
        {
            current = current.Parent;
        }

        Assert.NotNull(current);
        return File.ReadAllText(Path.Combine(current!.FullName, relativePath));
    }
}
