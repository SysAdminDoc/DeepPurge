using System.Text.Json;
using DeepPurge.Core.Execution;
using Xunit;

namespace DeepPurge.Tests;

public class PowerShellScriptTests
{
    [Fact]
    public void Json_with_curly_quotes_and_accents_survives_the_trip_through_powershell()
    {
        // Firefox's default-browser-agent task description quotes a setting
        // name in curly quotes; in the OEM code page they became a bare ".
        var result = ExternalProcessRunner.Run(PowerShellScript.Command(
            "[pscustomobject]@{ D = 'update the ' + [char]0x201C + 'agent.enabled' + [char]0x201D + ' pref, caf' + [char]0xE9 } | ConvertTo-Json -Compress",
            TimeSpan.FromSeconds(60)));

        Assert.True(result.Success, result.CombinedOutput);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.Equal(
            "update the \u201Cagent.enabled\u201D pref, caf\u00E9",
            doc.RootElement.GetProperty("D").GetString());
    }
}
