using RAID_Util.Helpers;

namespace RAID_Util.Tests;

public class DeviceNamesTests
{
    [Theory]
    [InlineData("/dev/sda", "sda")]
    [InlineData("/dev/sda1", "sda")]
    [InlineData("/dev/vdb", "vdb")]
    [InlineData("/dev/vdb1", "vdb")]
    [InlineData("/dev/xvdc", "xvdc")]
    [InlineData("/dev/hdd2", "hdd")]
    [InlineData("/dev/nvme0n1", "nvme0n1")]
    [InlineData("/dev/nvme0n1p1", "nvme0n1")]
    [InlineData("/dev/mmcblk0", "mmcblk0")]
    [InlineData("/dev/mmcblk0p1", "mmcblk0")]
    public void BaseNameStripsPartitions(string device, string expected)
    {
        Assert.Equal(expected, DeviceNames.BaseName(device));
    }

    [Fact]
    public void FindsVirtioDevicesInMdadmDetail()
    {
        const string line = "       0       252       16        0        active sync   /dev/vdb";

        Assert.Equal(new[] { "vdb" }, DeviceNames.FindDevicePaths(line));
    }

    [Fact]
    public void FindsMixedDeviceTypesInMdadmDetail()
    {
        const string line = "       1       8       17        1        active sync   /dev/sdb1";

        Assert.Equal(new[] { "sdb1" }, DeviceNames.FindDevicePaths(line));
    }

    [Fact]
    public void FindsNvmePartitionInMdadmDetail()
    {
        const string line = "       2       259        2        0        active sync   /dev/nvme0n1p3";

        Assert.Equal(new[] { "nvme0n1p3" }, DeviceNames.FindDevicePaths(line));
    }

    [Fact]
    public void FindsVirtioMembersInMdstatLine()
    {
        const string line = "md0 : active raid5 vdc[1] vdd[2] vdb[0]";

        Assert.Equal(
            new[] { "vdc", "vdd", "vdb" },
            DeviceNames.FindDeviceNames(line));
    }

    [Fact]
    public void FindsLoopAndDeviceMapperMembers()
    {
        const string line = "md1 : active raid5 loop3[3] loop2[2] dm-0[1] loop0[0]";

        Assert.Equal(
            new[] { "loop3", "loop2", "dm-0", "loop0" },
            DeviceNames.FindDeviceNames(line));
    }

    [Fact]
    public void DoesNotTreatRaidLevelAsDevice()
    {
        const string line = "md0 : active raid5 vdc[1] vdd[2] vdb[0]";

        Assert.DoesNotContain("raid5", DeviceNames.FindDeviceNames(line));
        Assert.DoesNotContain("md0", DeviceNames.FindDeviceNames(line));
    }
}
