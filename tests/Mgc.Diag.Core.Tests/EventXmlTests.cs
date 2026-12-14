using Mgc.Diag.Events;

namespace Mgc.Diag.Tests;

public class EventXmlTests
{
    [Fact]
    public void Reads_an_export_without_a_root_element()
    {
        var events = Fixture.Events("gpu-blackscreen.xml");
        Assert.Equal(6, events.Count);
        var power = events.Single(e => e.EventId == 41);
        Assert.Equal("Microsoft-Windows-Kernel-Power", power.Provider);
        Assert.Equal(EventLevel.Critical, power.Level);
        Assert.Equal("System", power.Log);
        Assert.Equal("MGC-PC04", power.Computer);
        Assert.Equal("0", power.Named("BugcheckCode"));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 16, 53, 10, 500, TimeSpan.Zero), power.Time);
    }

    [Fact]
    public void Reads_an_export_with_a_root_and_skips_junk()
    {
        var events = Fixture.Events("bluescreens.xml");
        Assert.Equal(7, events.Count);
    }

    [Fact]
    public void Keeps_unnamed_values_in_order_and_the_rendered_message()
    {
        var display = Fixture.Events("gpu-blackscreen.xml").Single(e => e.EventId == 4101);
        Assert.Equal("nvlddmkm", display.Value(0));
        Assert.Equal("", display.Value(5));
        Assert.StartsWith("Display driver nvlddmkm stopped responding", display.Message);
    }

    [Fact]
    public void An_unreadable_event_is_null_not_an_exception()
    {
        Assert.Null(EventXml.Parse("<Event><nope/></Event>"));
        Assert.Null(EventXml.Parse("not xml"));
    }

    [Fact]
    public void A_message_given_by_Windows_wins_over_the_export()
    {
        var xml = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Display'/><EventID>4101</EventID><Level>3</Level><TimeCreated SystemTime='2026-12-14T16:51:58Z'/><Channel>System</Channel><Computer>X</Computer></System></Event>";
        Assert.Equal("from Windows", EventXml.Parse(xml, "from Windows")!.Message);
    }
}
