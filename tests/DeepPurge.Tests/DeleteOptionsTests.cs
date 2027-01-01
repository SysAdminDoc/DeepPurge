using DeepPurge.Core.App;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public class DeleteOptionsTests
{
    [Fact]
    public void Saved_age_limits_reach_junk_and_evidence_cleaning_only()
    {
        var settings = new AppSettings { MinAgeDaysJunk = 7, MinAgeDaysEvidence = 3 };

        Assert.Equal(7, DeleteOptions.SettingsAgeFor("junk", settings));
        Assert.Equal(3, DeleteOptions.SettingsAgeFor("Evidence", settings));
        Assert.Equal(0, DeleteOptions.SettingsAgeFor("dev", settings));

        settings.MinAgeDaysJunk = -4;
        Assert.Equal(0, DeleteOptions.SettingsAgeFor("junk", settings));
    }
}
