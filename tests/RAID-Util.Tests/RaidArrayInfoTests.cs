using RAID_Util.Models;

namespace RAID_Util.Tests;

public class RaidArrayInfoTests
{
    [Fact]
    public void ReshapeIsAnActiveOperationWithItsOwnLabel()
    {
        var array = new RaidArrayInfo
        {
            State = RaidArrayState.Reshaping,
            Operation = "reshape",
            RebuildProgress = 12.5
        };

        Assert.True(array.IsOperationActive);
        Assert.True(array.IsReshaping);
        Assert.Equal("Reshaping", array.OperationLabel);
    }

    [Fact]
    public void FinishedOperationIsNoLongerActive()
    {
        var array = new RaidArrayInfo
        {
            State = RaidArrayState.Clean,
            Operation = "",
            RebuildProgress = 100
        };

        Assert.False(array.IsOperationActive);
        Assert.Equal("", array.OperationLabel);
    }

    [Fact]
    public void OperationLabelFallsBackToStateWhenMdstatIsMissing()
    {
        var array = new RaidArrayInfo
        {
            State = RaidArrayState.Reshaping,
            Operation = ""
        };

        Assert.True(array.IsOperationActive);
        Assert.Equal("Reshaping", array.OperationLabel);
    }

    [Theory]
    [InlineData("RAID1")]
    [InlineData("RAID5")]
    [InlineData("RAID6")]
    [InlineData("RAID10")]
    [InlineData("raid1")]
    [InlineData("raid5")]
    [InlineData("raid 6")]
    [InlineData("RAID-10")]
    public void RedundantLevelsExposeMemberAndSyncCapabilities(string level)
    {
        var array = new RaidArrayInfo { Level = level };

        Assert.True(array.SupportsCheck, $"{level} should support check");
        Assert.True(array.SupportsRepair, $"{level} should support repair");
        Assert.True(array.SupportsDiskRemoval, $"{level} should allow disk removal");
        Assert.True(array.SupportsFaultyMark, $"{level} should allow marking a disk faulty");
        Assert.True(array.SupportsSpare, $"{level} should allow spare management");
        Assert.True(array.SupportsRecovery, $"{level} should allow recovery");
        Assert.False(array.IsRaid0);
        Assert.False(array.IsLinear);
    }

    [Theory]
    [InlineData("RAID0")]
    [InlineData("raid0")]
    [InlineData("LINEAR")]
    [InlineData("linear")]
    [InlineData("JBOD")]
    public void NonRedundantLevelsDoNotExposeRedundancyActions(string level)
    {
        var array = new RaidArrayInfo { Level = level };

        Assert.False(array.SupportsCheck);
        Assert.False(array.SupportsRepair);
        Assert.False(array.SupportsDiskRemoval);
        Assert.False(array.SupportsFaultyMark);
        Assert.False(array.SupportsSpare);
        Assert.False(array.SupportsRecovery);
    }

    [Fact]
    public void Raid0AndLinearAreDetectedRegardlessOfCase()
    {
        Assert.True(new RaidArrayInfo { Level = "RAID0" }.IsRaid0);
        Assert.True(new RaidArrayInfo { Level = "raid0" }.IsRaid0);
        Assert.True(new RaidArrayInfo { Level = "LINEAR" }.IsLinear);
        Assert.True(new RaidArrayInfo { Level = "linear" }.IsLinear);
        Assert.True(new RaidArrayInfo { Level = "JBOD" }.IsLinear);
    }
}
