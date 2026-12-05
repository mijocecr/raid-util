using RAID_Util.Helpers;

namespace RAID_Util.Tests;

public class ProgressFormatTests
{
    [Theory]
    [InlineData(null, "N/A")]
    [InlineData(0.0, "< 1 min")]
    [InlineData(42.3, "42.3 min")]
    [InlineData(60.0, "1 h")]
    [InlineData(75.0, "1 h 15 min")]
    [InlineData(125.0, "2 h 5 min")]
    public void MinutesAreFormattedForDisplay(double? minutes, string expected)
    {
        Assert.Equal(expected, ProgressFormat.Minutes(minutes));
    }

    [Theory]
    [InlineData(null, "N/A")]
    [InlineData(0L, "N/A")]
    [InlineData(512L, "512 KB/s")]
    [InlineData(34567L, "33.8 MB/s")]
    public void SpeedIsFormattedForDisplay(long? kbps, string expected)
    {
        Assert.Equal(expected, ProgressFormat.Speed(kbps));
    }

    [Fact]
    public void BlocksAreFormattedWithInvariantSeparators()
    {
        Assert.Equal("1,309,440 / 10,475,520 blocks",
            ProgressFormat.Blocks(1309440, 10475520));
    }

    [Fact]
    public void OperationLabelsAreStable()
    {
        Assert.Equal("Reshaping", ProgressFormat.Label("reshape"));
        Assert.Equal("Resyncing", ProgressFormat.Label("resync"));
        Assert.Equal("Recovering", ProgressFormat.Label("recovery"));
        Assert.Equal("Checking", ProgressFormat.Label("verify"));
        Assert.Equal("Repairing", ProgressFormat.Label("repair"));
    }
}
