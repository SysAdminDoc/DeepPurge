using System.Text.Json;
using DeepPurge.Core.Firewall;
using Xunit;

namespace DeepPurge.Tests;

public class FirewallRollbackTests
{
    [Fact]
    public void Rollback_keeps_protocol_ports_addresses_service_and_description()
    {
        // The shape CaptureRule's ConvertTo-Json gives for an "allow TCP 3389
        // from one subnet" rule.
        using var doc = JsonDocument.Parse("""
            {"Name":"{11111111-2222-3333-4444-555555555555}","DisplayName":"Lab RDP","Description":"Remote Desktop for the lab",
             "Group":"Lab rules","Direction":"Inbound","Action":"Allow","Enabled":"True","Profile":"Domain, Private",
             "Program":"C:\\Tools\\rdp's host.exe","Service":"TermService","Protocol":"TCP","IcmpType":["Any"],
             "LocalPort":["3389"],"RemotePort":["Any"],"LocalAddress":["Any"],"RemoteAddress":["10.1.2.0/255.255.255.0","10.9.0.5"]}
            """);

        var command = FirewallRuleScanner.BuildRollbackCommand(FirewallRuleScanner.ParseDefinition(doc.RootElement));

        Assert.Equal(
            "New-NetFirewallRule -Name '{11111111-2222-3333-4444-555555555555}' -DisplayName 'Lab RDP' " +
            "-Direction 'Inbound' -Action 'Allow' -Enabled 'True' -Profile 'Domain, Private' " +
            "-Description 'Remote Desktop for the lab' -Group 'Lab rules' -Program 'C:\\Tools\\rdp''s host.exe' " +
            "-Service 'TermService' -Protocol 'TCP' -LocalPort '3389' " +
            "-RemoteAddress '10.1.2.0/255.255.255.0','10.9.0.5'",
            command);
    }
}
