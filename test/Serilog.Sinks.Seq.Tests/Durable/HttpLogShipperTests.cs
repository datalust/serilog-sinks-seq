using System.Text;
using Serilog.Sinks.Seq.Durable;
using Serilog.Sinks.Seq.Tests.Support;
using Xunit;

namespace Serilog.Sinks.Seq.Tests.Durable;

public class HttpLogShipperTests
{
    // Regression test for the durable-mode day-rollover scenario: a short-lived process
    // creates a new buffer file each day, and the single shipping pass that runs on
    // disposal must cross file boundaries (housekeeping included) so that the previous
    // day's file and the current day's file are both shipped before exit.
    [Fact]
    public void DisposePassShipsAcrossFileBoundaries()
    {
        using var folder = new TempFolder();
        var bufferBaseFilename = Path.Combine(folder.Path, "buffer");

        var today = DateTime.Today;
        var oldestFilename = BufferFilename(bufferBaseFilename, today.AddDays(-2));
        var yesterdayFilename = BufferFilename(bufferBaseFilename, today.AddDays(-1));
        var todayFilename = BufferFilename(bufferBaseFilename, today);

        // The oldest file was fully shipped by an earlier run.
        WriteBufferFile(oldestFilename, "shipped earlier");
        // Yesterday's file was left behind, unshipped.
        WriteBufferFile(yesterdayFilename, "yesterday one", "yesterday two");
        // Today's file holds the current (short-lived) run's event.
        WriteBufferFile(todayFilename, "today one");

        // The bookmark rests at the end of the oldest file, as observed in the report.
        var fileSet = new FileSet(bufferBaseFilename);
        using (var bookmarkFile = fileSet.OpenBookmarkFile())
        {
            bookmarkFile.WriteBookmark(new FileSetPosition(new FileInfo(oldestFilename).Length, oldestFilename));
        }

        var ingestionApi = new TestIngestionApi();
        var shipper = new HttpLogShipper(
            fileSet,
            ingestionApi,
            batchPostingLimit: 100,
            // The timer never fires within the test; disposal runs a single final pass.
            period: TimeSpan.FromHours(1),
            eventBodyLimitBytes: null,
            new ControlledLevelSwitch(),
            retainedInvalidPayloadsLimitBytes: null,
            bufferSizeLimitBytes: null);

        shipper.Dispose();

        var shipped = string.Concat(ReadPayloads(ingestionApi));
        Assert.Contains("yesterday one", shipped);
        Assert.Contains("yesterday two", shipped);
        Assert.Contains("today one", shipped);
        Assert.DoesNotContain("shipped earlier", shipped);

        // The drained oldest file is cleaned up, and the bookmark comes to rest at the
        // end of today's file.
        Assert.False(System.IO.File.Exists(oldestFilename));
        using var bookmark = fileSet.OpenBookmarkFile();
        var position = bookmark.TryReadBookmark();
        Assert.Equal(todayFilename, position.File);
        Assert.Equal(new FileInfo(todayFilename).Length, position.NextLineStart);
    }

    static string BufferFilename(string bufferBaseFilename, DateTime date) =>
        $"{bufferBaseFilename}-{date:yyyyMMdd}.clef";

    static void WriteBufferFile(string filename, params string[] events)
    {
        // Buffer files are written by the sink as UTF-8 with a BOM, one event per line.
        using var writer = new StreamWriter(filename, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        foreach (var e in events)
        {
            writer.WriteLine($"{{\"@t\":\"2026-01-01T00:00:00.000Z\",\"@mt\":\"{e}\"}}");
        }
    }

    static List<string> ReadPayloads(TestIngestionApi ingestionApi)
    {
        var payloads = new List<string>();
        while (ingestionApi.Ingested.TryRead(out var payload))
        {
            payloads.Add(payload.Payload);
        }

        return payloads;
    }
}
