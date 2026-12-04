using RAID_Util.Helpers;

namespace RAID_Util.Tests;

public class PathUtilTests
{
    [Fact]
    public void ExpandsTildeToHome()
    {
        Assert.Equal(PathUtil.Home, PathUtil.ExpandHome("~"));
    }

    [Fact]
    public void ExpandsTildePrefixToHome()
    {
        Assert.Equal(
            Path.Combine(PathUtil.Home, ".config", "raid-util", "logs"),
            PathUtil.ExpandHome("~/.config/raid-util/logs"));
    }

    [Fact]
    public void LeavesAbsolutePathUntouched()
    {
        const string path = "/var/log/raid-util";
        Assert.Equal(path, PathUtil.ExpandHome(path));
    }

    [Fact]
    public void LeavesRelativePathUntouched()
    {
        Assert.Equal("logs", PathUtil.ExpandHome("logs"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyInputReturnsEmpty(string? input)
    {
        Assert.Equal(string.Empty, PathUtil.ExpandHome(input));
    }

    [Fact]
    public void ResolveKeepsRootedExpandedPaths()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "raid-util-base");

        Assert.Equal(
            Path.Combine(PathUtil.Home, "logs"),
            PathUtil.Resolve("~/logs", baseDir));
    }

    [Fact]
    public void ResolveCombinesRelativePathsWithBaseDirectory()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "raid-util-base");

        Assert.Equal(
            Path.Combine(baseDir, "logs"),
            PathUtil.Resolve("logs", baseDir));
    }
}
