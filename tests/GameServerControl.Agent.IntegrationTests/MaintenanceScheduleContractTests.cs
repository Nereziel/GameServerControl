using GameServerControl.Agent.Servers;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class MaintenanceScheduleContractTests
{
    [Fact]
    public void Task_xml_round_trips_weekday_without_english_console_output()
    {
        const string xml = """
<Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers><CalendarTrigger><StartBoundary>2026-11-18T04:00:00</StartBoundary>
    <ScheduleByWeek><DaysOfWeek><Friday /></DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek>
  </CalendarTrigger></Triggers>
</Task>
""";
        var (start, weekday) = MaintenanceScheduler.ParseTaskXml(xml);
        Assert.Equal(4, start?.Hour);
        Assert.Equal(DayOfWeek.Friday, weekday);
    }

    [Fact]
    public void Invalid_task_xml_returns_no_schedule()
    {
        var (start, weekday) = MaintenanceScheduler.ParseTaskXml("not xml");
        Assert.Null(start);
        Assert.Null(weekday);
    }
    [Theory]
    [InlineData(unchecked((int)0x80070002), true)] // missing task
    [InlineData(unchecked((int)0x80070005), false)] // access denied
    [InlineData(unchecked((int)0x800706BA), false)] // RPC server unavailable
    [InlineData(unchecked((int)0x80041315), false)] // service not running
    [InlineData(unchecked((int)0x8004130D), false)] // cannot open task
    public void Only_explicit_missing_task_hresult_is_absence(int hresult, bool expected)
        => Assert.Equal(expected, WindowsTaskQuery.IsMissingTaskError(hresult));

    [Fact]
    public async Task Real_windows_scheduler_distinguishes_a_missing_task()
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RUNNER_TEMP"))) return;
        var name = "GSC-Query-Test-" + Guid.NewGuid().ToString("N");
        Assert.Null(await WindowsTaskQuery.ReadXmlAsync(name));
    }

}
