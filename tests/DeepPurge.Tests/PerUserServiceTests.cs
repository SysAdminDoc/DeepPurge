using DeepPurge.Core.Security;
using DeepPurge.Core.Services;
using Xunit;

namespace DeepPurge.Tests;

public sealed class PerUserServiceTests
{
    [Fact]
    public void Per_user_instances_sit_under_their_template_and_only_third_party_templates_can_change()
    {
        var windowsTemplate = new ServiceEntry
        {
            Name = "CDPUserSvc", DisplayName = "Connected Devices Platform User Service", ServiceType = 0x60,
            SignerSubject = "Microsoft Windows", SignatureStatus = SignatureStatus.Signed,
        };
        var instance = new ServiceEntry
        {
            Name = "CDPUserSvc_4a2b1", DisplayName = "Connected Devices Platform User Service_4a2b1", ServiceType = 0xE0,
            TemplateName = "CDPUserSvc",
        };
        var vendorTemplate = new ServiceEntry
        {
            Name = "ContosoSync", DisplayName = "Contoso Sync Helper", ServiceType = 0x50,
            SignerSubject = "Contoso Ltd", SignatureStatus = SignatureStatus.Signed,
        };
        var plain = new ServiceEntry { Name = "ContosoUpdater", DisplayName = "Aardvark Updater", ServiceType = 16 };

        var ordered = ServiceScanner.GroupPerUserInstances(new[] { instance, vendorTemplate, plain, windowsTemplate });
        Assert.Equal(new[] { "ContosoUpdater", "CDPUserSvc", "CDPUserSvc_4a2b1", "ContosoSync" }, ordered.Select(e => e.Name));

        Assert.False(windowsTemplate.MutationSupported);
        Assert.False(instance.MutationSupported);
        Assert.Contains("template", instance.PerUserRefusal);
        Assert.True(vendorTemplate.MutationSupported);
        Assert.Equal("Per-user instance of CDPUserSvc", instance.KindDisplay);
        Assert.Equal(string.Empty, plain.KindDisplay);
    }
}
