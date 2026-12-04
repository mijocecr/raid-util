using RAID_Util.Helpers;

namespace RAID_Util.Tests;

public class MdadmConfTests : IDisposable
{
    private readonly string _etc;

    public MdadmConfTests()
    {
        _etc = Path.Combine(
            Path.GetTempPath(),
            "raid-util-mdadm-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(_etc);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_etc, recursive: true);
        }
        catch (IOException)
        {
            // Nada que hacer: es un directorio temporal de test.
        }
    }

    [Fact]
    public void UsesDebianStylePathWhenItExists()
    {
        var debian = Path.Combine(_etc, "mdadm");
        Directory.CreateDirectory(debian);
        File.WriteAllText(Path.Combine(debian, "mdadm.conf"), "DEVICE partitions");
        File.WriteAllText(Path.Combine(_etc, "mdadm.conf"), "DEVICE partitions");

        Assert.Equal(
            Path.Combine(_etc, "mdadm", "mdadm.conf"),
            MdadmConf.ResolvePath(_etc));
    }

    [Fact]
    public void UsesPlainPathWhenOnlyItExists()
    {
        File.WriteAllText(Path.Combine(_etc, "mdadm.conf"), "DEVICE partitions");

        Assert.Equal(
            Path.Combine(_etc, "mdadm.conf"),
            MdadmConf.ResolvePath(_etc));
    }

    [Fact]
    public void UsesDebianStylePathOnDebianWithoutExistingFile()
    {
        File.WriteAllText(Path.Combine(_etc, "debian_version"), "13.0");

        Assert.Equal(
            Path.Combine(_etc, "mdadm", "mdadm.conf"),
            MdadmConf.ResolvePath(_etc));
    }

    [Fact]
    public void UsesPlainPathOnFedoraWithoutExistingFile()
    {
        Assert.Equal(
            Path.Combine(_etc, "mdadm.conf"),
            MdadmConf.ResolvePath(_etc));
    }

    [Fact]
    public void BuildContentReplacesArraysAndKeepsOtherDirectives()
    {
        const string existing =
            "# mdadm.conf\n" +
            "DEVICE partitions\n" +
            "MAILADDR admin@example.com\n" +
            "ARRAY /dev/md0 metadata=1.2 UUID=old\n";

        const string scan =
            "ARRAY /dev/md0 metadata=1.2 UUID=new\n" +
            "ARRAY /dev/md1 metadata=1.2 UUID=other\n";

        var content = MdadmConf.BuildContent(existing, scan);

        Assert.DoesNotContain("UUID=old", content);
        Assert.Contains("MAILADDR admin@example.com", content);
        Assert.Contains(scan.Trim(), content);
        Assert.Equal(1, CountLinesStartingWith(content, "DEVICE "));
        Assert.Equal(1, CountLinesStartingWith(content, "MAILADDR "));
    }

    [Fact]
    public void BuildContentAddsDefaultsWhenThereIsNoExistingFile()
    {
        var content = MdadmConf.BuildContent(
            null, "ARRAY /dev/md0 metadata=1.2 UUID=new\n");

        Assert.Contains("DEVICE partitions", content);
        Assert.Contains("MAILADDR root", content);
        Assert.Contains("ARRAY /dev/md0 metadata=1.2 UUID=new", content);
    }

    [Fact]
    public void BuildContentHandlesWindowsLineEndings()
    {
        var content = MdadmConf.BuildContent(
            "DEVICE partitions\r\nARRAY /dev/md0 UUID=old\r\n",
            "ARRAY /dev/md0 UUID=new");

        Assert.DoesNotContain("UUID=old", content);
        Assert.DoesNotContain("\r", content);
        Assert.Contains("ARRAY /dev/md0 UUID=new", content);
    }

    private static int CountLinesStartingWith(string text, string prefix) =>
        text.Split('\n')
            .Count(line => line.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
