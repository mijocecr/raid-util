using RAID_Util.Helpers;

namespace RAID_Util.Tests;

public class RaidHealthTests
{
    private const string HealthyRaid5 = """
        Personalities : [raid5]
        md0 : active raid5 vde[3] vdc[1] vdb[0] vdd[2]
              15713280 blocks super 1.2 level 5, 512k chunk, algorithm 2 [4/4] [UUUU]

        unused devices: <none>
        """;

    private const string FaultyRaid5 = """
        Personalities : [raid5]
        md1 : active raid5 loop2[2] loop1[1] loop0[0](F)
              200704 blocks super 1.2 level 5, 512k chunk, algorithm 2 [3/2] [_UU]

        unused devices: <none>
        """;

    private const string RemovedRaid5 = """
        Personalities : [raid5]
        md1 : active raid5 loop2[2] loop1[1]
              200704 blocks super 1.2 level 5, 512k chunk, algorithm 2 [3/2] [_UU]

        unused devices: <none>
        """;

    private const string InitialResyncRaid5 = """
        Personalities : [raid5]
        md1 : active raid5 loop2[3] loop1[1] loop0[0]
              405504 blocks super 1.2 level 5, 512k chunk, algorithm 2 [3/2] [UU_]
              [>....................]  recovery =  1.2% (2560/202752) finish=1.2min speed=2560K/sec

        unused devices: <none>
        """;

    private const string RebuildingRaid5 = """
        Personalities : [raid5]
        md1 : active raid5 loop0[3] loop2[2] loop1[1]
              200704 blocks super 1.2 level 5, 512k chunk, algorithm 2 [3/2] [_UU]
              [>....................]  recovery =  2.0% (2176/100352) finish=0.7min speed=2176K/sec

        unused devices: <none>
        """;

    private const string CheckingRaid5 = """
        Personalities : [raid5]
        md0 : active raid5 vdc[1] vdd[2] vdb[0]
              10475520 blocks super 1.2 level 5, 512k chunk, algorithm 2 [3/3] [UUU]
              [==>..................]  check =  5.0% (523776/10475520) finish=10.0min speed=16000K/sec

        unused devices: <none>
        """;

    private const string HealthyWithIdleSpare = """
        Personalities : [raid5]
        md1 : active raid5 loop3[3](S) loop2[2] loop1[1] loop0[0]
              200704 blocks super 1.2 level 5, 512k chunk, algorithm 2 [3/3] [UUU]

        unused devices: <none>
        """;

    [Fact]
    public void HealthyArrayIsHealthy()
    {
        var array = RaidHealthClassifier.Assess("md0", HealthyRaid5);

        Assert.Equal(RaidHealthLevel.Healthy, array.Health);
        Assert.False(array.HasFaultyMember);
        Assert.False(array.IsDegraded);
        Assert.False(array.IsRebuilding);
        Assert.False(array.HasOperation);
        Assert.Equal(0, array.MissingMembers);
        Assert.Equal(0, array.FailedMembers);

        Assert.Equal(4, array.State.RaidDevices);
        Assert.Equal(4, array.State.ActiveDevices);
        Assert.Equal(4, array.State.MemberDevices);
    }

    [Fact]
    public void FaultyDiskIsCriticalAndReportsItsDevice()
    {
        var array = RaidHealthClassifier.Assess("md1", FaultyRaid5);

        Assert.Equal(RaidHealthLevel.Critical, array.Health);
        Assert.True(array.HasFaultyMember);
        Assert.False(array.IsDegraded); // el fallo se informa por separado
        Assert.Equal(1, array.MissingMembers);
        Assert.Equal(1, array.FailedMembers);
        Assert.Equal(2, array.State.ActiveDevices); // [_UU] = dos discos en sync
        Assert.Contains("loop0", array.FaultyDevices);
    }

    [Fact]
    public void MissingDiskWithoutRebuildIsDegraded()
    {
        var array = RaidHealthClassifier.Assess("md1", RemovedRaid5);

        Assert.Equal(RaidHealthLevel.Critical, array.Health);
        Assert.True(array.IsDegraded);
        Assert.False(array.IsRebuilding);
        Assert.False(array.HasFaultyMember);
        Assert.Equal(1, array.MissingMembers);
        Assert.Equal(1, array.FailedMembers);
    }

    [Fact]
    public void InitialSyncIsWarningNotDegraded()
    {
        var array = RaidHealthClassifier.Assess("md1", InitialResyncRaid5);

        Assert.Equal(RaidHealthLevel.Warning, array.Health);
        Assert.True(array.IsRebuilding);
        Assert.False(array.IsDegraded);
        Assert.False(array.HasFaultyMember);
        Assert.Equal(1, array.MissingMembers);
        Assert.Equal(0, array.FailedMembers);
        Assert.Equal("recovery", array.Progress!.Operation);
    }

    [Fact]
    public void InitialResyncWithFullSlotMapIsWarningNotDegraded()
    {
        // Al crear un RAID5 el kernel muestra todas las ranuras como U
        // mientras hace el "resync" inicial: no es un array degradado.
        const string mdstat = """
            Personalities : [raid5]
            md0 : active raid5 sdc[2] sdb[1] sda[0]
                  1046528 blocks super 1.2 level 5, 512k chunk, algorithm 2 [3/3] [UUU]
                  [>....................]  resync =  0.1% (1234/1046528) finish=30.0min speed=500K/sec

            unused devices: <none>
            """;

        var array = RaidHealthClassifier.Assess("md0", mdstat);

        Assert.Equal(RaidHealthLevel.Warning, array.Health);
        Assert.True(array.HasOperation);
        Assert.False(array.IsRebuilding);
        Assert.False(array.IsDegraded);
        Assert.Equal(0, array.MissingMembers);
        Assert.Equal(0, array.FailedMembers);
    }

    [Fact]
    public void RebuildOntoSpareIsWarningNotDegraded()
    {
        var array = RaidHealthClassifier.Assess("md1", RebuildingRaid5);

        Assert.Equal(RaidHealthLevel.Warning, array.Health);
        Assert.True(array.IsRebuilding);
        Assert.False(array.IsDegraded);
        Assert.Equal(1, array.MissingMembers);
        Assert.Equal(0, array.FailedMembers);
    }

    [Fact]
    public void SysfsRecoverVerbIsTreatedAsRebuilding()
    {
        // Si mdstat aún no publica la línea de progreso pero sysfs ya dice
        // "recover", el array se reconstruye: no debe marcarse como degradado.
        const string mdstat = """
            Personalities : [raid5]
            md1 : active raid5 loop0[3] loop2[2] loop1[1]
                  200704 blocks super 1.2 level 5, 512k chunk, algorithm 2 [3/2] [_UU]

            unused devices: <none>
            """;

        var sysfs = new SysfsArrayInfo(
            "clean",
            1,
            "recover",
            new[]
            {
                new SysfsMemberInfo("loop0", "spare"),
                new SysfsMemberInfo("loop2", "in_sync"),
                new SysfsMemberInfo("loop1", "in_sync")
            });

        var array = RaidHealthClassifier.Assess("md1", mdstat, sysfs);

        Assert.Equal(RaidHealthLevel.Warning, array.Health);
        Assert.True(array.IsRebuilding);
        Assert.False(array.IsDegraded);
        Assert.Equal(1, array.MissingMembers);
        Assert.Equal(0, array.FailedMembers);
    }

    [Fact]
    public void ScrubOfHealthyArrayIsWarning()
    {
        var array = RaidHealthClassifier.Assess("md0", CheckingRaid5);

        Assert.Equal(RaidHealthLevel.Warning, array.Health);
        Assert.True(array.HasOperation);
        Assert.False(array.IsRebuilding);
        Assert.False(array.IsDegraded);
        Assert.Equal(0, array.MissingMembers);
    }

    [Fact]
    public void AutoReadOnlyIsAHealthyState()
    {
        const string mdstat = """
            Personalities : [raid1]
            md0 : active (auto-read-only) raid1 sda1[0] sdb1[1]
                  976630336 blocks super 1.2 [2/2] [UU]

            unused devices: <none>
            """;

        var block = MdstatParser.GetArrayLine(mdstat, "md0");
        var array = RaidHealthClassifier.Assess("md0", mdstat);

        Assert.Equal(RaidHealthLevel.Healthy, array.Health);
        Assert.False(array.IsReadOnly);
        Assert.False(MdstatParser.IsDegradedLine(block));
    }

    [Fact]
    public void ExplicitReadOnlyIsWarning()
    {
        const string mdstat = """
            Personalities : [raid1]
            md0 : active (read-only) raid1 sda1[0] sdb1[1]
                  976630336 blocks super 1.2 [2/2] [UU]

            unused devices: <none>
            """;

        var array = RaidHealthClassifier.Assess("md0", mdstat);

        Assert.Equal(RaidHealthLevel.Warning, array.Health);
        Assert.True(array.IsReadOnly);
        Assert.False(array.HasFaultyMember);
    }

    [Fact]
    public void InactiveArrayIsCritical()
    {
        const string mdstat = """
            Personalities : [raid1]
            md0 : inactive sda1[0] sdb1[1]

            unused devices: <none>
            """;

        var array = RaidHealthClassifier.Assess("md0", mdstat);

        Assert.Equal(RaidHealthLevel.Critical, array.Health);
        Assert.True(array.IsInactive);
    }

    [Fact]
    public void FaultyMemberFromSysfsIsDetectedEvenIfMdstatMissesIt()
    {
        var sysfs = new SysfsArrayInfo(
            "clean",
            0,
            "idle",
            new[]
            {
                new SysfsMemberInfo("vdb", "faulty"),
                new SysfsMemberInfo("vdc", "in_sync")
            });

        var array = RaidHealthClassifier.Assess("md0", HealthyRaid5, sysfs);

        Assert.Equal(RaidHealthLevel.Critical, array.Health);
        Assert.True(array.HasFaultyMember);
        Assert.Equal(1, array.FailedMembers);
        Assert.Contains("vdb", array.FaultyDevices);
    }

    [Fact]
    public void DisksSummaryShowsTotalActiveAndSpare()
    {
        var arrays = new[]
        {
            RaidHealthClassifier.Assess("md1", HealthyWithIdleSpare)
        };

        Assert.Equal("Total: 4 | Active: 3 | Failed: 0 | Spare: 1",
            RaidStatusSummary.Disks(arrays));
    }

    [Fact]
    public void DisksSummaryDoesNotReportRebuildingDiskAsFailed()
    {
        var arrays = new[]
        {
            RaidHealthClassifier.Assess("md1", RebuildingRaid5)
        };

        Assert.Equal("Total: 3 | Active: 2 | Failed: 0 | Rebuilding: 1",
            RaidStatusSummary.Disks(arrays));
    }

    [Fact]
    public void DisksSummaryReportsRemovedDiskAsFailed()
    {
        var arrays = new[]
        {
            RaidHealthClassifier.Assess("md1", RemovedRaid5)
        };

        Assert.Equal("Total: 3 | Active: 2 | Failed: 1",
            RaidStatusSummary.Disks(arrays));
    }

    [Fact]
    public void OverallHealthUsesWorstArray()
    {
        var healthy = RaidHealthClassifier.Assess("md0", HealthyRaid5);
        var warning = RaidHealthClassifier.Assess("md0", CheckingRaid5);
        var critical = RaidHealthClassifier.Assess("md1", RemovedRaid5);

        Assert.Equal("Healthy", RaidStatusSummary.OverallHealth(new[] { healthy }));
        Assert.Equal("Warning", RaidStatusSummary.OverallHealth(new[] { healthy, warning }));
        Assert.Equal("Critical", RaidStatusSummary.OverallHealth(new[] { healthy, warning, critical }));
        Assert.Equal("No RAID Detected", RaidStatusSummary.OverallHealth(Array.Empty<RaidArrayAssessment>()));
    }
}
