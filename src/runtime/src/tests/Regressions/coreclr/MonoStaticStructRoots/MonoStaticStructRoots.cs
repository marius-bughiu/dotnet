using System;
using Xunit;

public static class MonoStaticStructRoots
{
    private struct Header { public string Description; public Guid Id; }
    private struct Record { public Header Header; public object Owner; public DateTime Time; }
    private static Record s_record;

    [Fact]
    public static void TestEntryPoint()
    {
        var owner = new object();
        var id = Guid.NewGuid();
        s_record = new Record { Header = new Header { Description = new string('a', 24), Id = id }, Owner = owner, Time = DateTime.UnixEpoch };
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        Assert.Equal(id, s_record.Header.Id);
        Assert.Equal(new string('a', 24), s_record.Header.Description);
        Assert.Same(owner, s_record.Owner);
        Assert.Equal(DateTime.UnixEpoch, s_record.Time);
        Console.WriteLine($"Validated a nested static value type using {typeof(object).Assembly.Location}");
    }
}
