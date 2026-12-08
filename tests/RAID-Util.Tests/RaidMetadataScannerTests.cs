using RAID_Util.Helpers;

namespace RAID_Util.Tests;

public class RaidMetadataScannerTests
{
    private const string Uuid = "11111111:22222222:33333333:44444444";

    private static string Examine(
        string role,
        string arrayState = "AAAA",
        int raidDevices = 4,
        int totalDevices = 4,
        string name = "host:0",
        string level = "raid5",
        string uuid = Uuid)
    {
        return $"""
/dev/sdb1:
          Magic : a92b4efc
        Version : 1.2
    Feature Map : 0x1
     Array UUID : {uuid}
           Name : {name}  (local to host host)
  Creation Time : Mon Jan  1 00:00:00 2024
     Raid Level : {level}
   Raid Devices : {raidDevices}
  Total Devices : {totalDevices}
     Array Size : 3907028992 sectors (1862.89 GiB 2000.00 GB)
    Device Role : {role}
     Array State : {arrayState} ('A' == active, '.' == missing, 'R' == replacing)
""";
    }

    [Fact]
    public void ParsesExamineMetadata()
    {
        var meta = RaidMetadataScanner.ParseExamineOutput("/dev/sdb1", Examine("Active device 2"));

        Assert.NotNull(meta);
        Assert.Equal(Uuid, meta!.Uuid);
        Assert.Equal("host:0", meta.Name);
        Assert.Equal("raid5", meta.Level);
        Assert.Equal(4, meta.RaidDevices);
        Assert.Equal(4, meta.TotalDevices);
        Assert.Equal(2, meta.DeviceIndex);
        Assert.Equal("AAAA", meta.ArrayState);
        Assert.Contains("1862.89 GiB", meta.TotalSize);
    }

    [Fact]
    public void CompleteStoppedArrayHasNoMissingDisks()
    {
        var members = Enumerable.Range(0, 4)
            .Select(i => RaidMetadataScanner.ParseExamineOutput(
                $"/dev/sd{(char)('b' + i)}1", Examine($"Active device {i}"))!)
            .ToList();

        var arrays = RaidMetadataScanner.GroupMembers(members);

        var array = Assert.Single(arrays);
        Assert.Equal("md0", array.Name);
        Assert.Equal("/dev/md0", array.Path);
        Assert.Equal("RAID5", array.Level);
        Assert.Equal(4, array.ExpectedDevices);
        Assert.Equal(4, array.FoundDevices);
        Assert.Equal(0, array.MissingDevices);
        Assert.False(array.IsIncomplete);
    }

    [Fact]
    public void MissingSlotsInArrayStateAreReported()
    {
        var members = Enumerable.Range(0, 3)
            .Select(i => RaidMetadataScanner.ParseExamineOutput(
                $"/dev/sd{(char)('b' + i)}1",
                Examine($"Active device {i}", arrayState: "A.AA"))!)
            .ToList();

        var array = Assert.Single(RaidMetadataScanner.GroupMembers(members));

        Assert.Equal(4, array.ExpectedDevices);
        Assert.Equal(3, array.FoundDevices);
        Assert.Equal(1, array.MissingDevices);
        Assert.True(array.IsIncomplete);
    }

    [Fact]
    public void StaleArrayStateStillReportsAnUnpluggedDisk()
    {
        // Los discos presentes pueden conservar "AAAA" aunque falte un miembro;
        // el recuento real (3 de 4) debe mandar igualmente.
        var members = Enumerable.Range(0, 3)
            .Select(i => RaidMetadataScanner.ParseExamineOutput(
                $"/dev/sd{(char)('b' + i)}1",
                Examine($"Active device {i}", arrayState: "AAAA"))!)
            .ToList();

        var array = Assert.Single(RaidMetadataScanner.GroupMembers(members));

        Assert.Equal(4, array.ExpectedDevices);
        Assert.Equal(3, array.FoundDevices);
        Assert.Equal(1, array.MissingDevices);
    }

    [Fact]
    public void SpareDoesNotCountAsMissing()
    {
        var members = Enumerable.Range(0, 4)
            .Select(i => RaidMetadataScanner.ParseExamineOutput(
                $"/dev/sd{(char)('b' + i)}1", Examine($"Active device {i}"))!)
            .ToList();

        members.Add(RaidMetadataScanner.ParseExamineOutput(
            "/dev/sdf1", Examine("Spare device 4", totalDevices: 5))!);

        var array = Assert.Single(RaidMetadataScanner.GroupMembers(members));

        Assert.Equal(4, array.ExpectedDevices);
        Assert.Equal(5, array.FoundDevices);
        Assert.Equal(0, array.MissingDevices);
    }

    [Fact]
    public void ActiveArraysAreExcluded()
    {
        var members = Enumerable.Range(0, 4)
            .Select(i => RaidMetadataScanner.ParseExamineOutput(
                $"/dev/sd{(char)('b' + i)}1", Examine($"Active device {i}"))!)
            .ToList();

        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Uuid };
        var arrays = RaidMetadataScanner.GroupMembers(members, active);

        Assert.Empty(arrays);
    }

    [Fact]
    public void MetadataNameWithoutDigitsBuildsReadableName()
    {
        var members = new[]
        {
            RaidMetadataScanner.ParseExamineOutput(
                "/dev/sdb1", Examine("Active device 0", name: "host:data", level: "raid1"))!
        };

        var array = Assert.Single(RaidMetadataScanner.GroupMembers(members));

        Assert.Equal("mddata", array.Name);
        Assert.Equal("RAID1", array.Level);
    }

    [Fact]
    public void OutputWithoutArrayUuidIsIgnored()
    {
        var output = """
/dev/sdb1:
     Raid Level : raid1
   Raid Devices : 2
""";

        Assert.Null(RaidMetadataScanner.ParseExamineOutput("/dev/sdb1", output));
    }

    [Fact]
    public void OlderMetadataWithoutArrayStateFallsBackToDeviceCount()
    {
        var output = """
/dev/sdb1:
     Array UUID : 11111111:22222222:33333333:44444444
           Name : host:1
     Raid Level : raid1
   Raid Devices : 2
    Device Role : Active device 0
""";

        var meta = RaidMetadataScanner.ParseExamineOutput("/dev/sdb1", output)!;
        var array = Assert.Single(RaidMetadataScanner.GroupMembers(new[] { meta }));

        Assert.Equal("", array.ArrayState);
        Assert.Equal(2, array.ExpectedDevices);
        Assert.Equal(1, array.MissingDevices);
    }

    [Fact]
    public void LegacyZeroNineMetadataUsesPlainUuidField()
    {
        var output = """
/dev/sdb1:
          Magic : a92b4efc
        Version : 00.90.03
     Raid Level : raid1
   Raid Devices : 2
  Total Devices : 2
Preferred Minor : 0

          State : clean
 Active Devices : 2
Working Devices : 2

           UUID : 12345678:90abcdef:12345678:90abcdef
    Device Role : Active device 0
""";

        var meta = RaidMetadataScanner.ParseExamineOutput("/dev/sdb1", output);

        Assert.NotNull(meta);
        Assert.Equal("12345678:90abcdef:12345678:90abcdef", meta!.Uuid);
        Assert.Equal(0, meta.DeviceIndex);
    }
}
