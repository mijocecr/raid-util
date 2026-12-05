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
}
