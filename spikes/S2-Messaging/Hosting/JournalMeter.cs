using System.Diagnostics.Metrics;

namespace Spikes.Messaging.Hosting;

/// <summary>Counts journal appends and their bytes through the Orleans journaling metrics, across every silo of the process.</summary>
public sealed class JournalMeter : IDisposable
{
    private readonly MeterListener _listener = new();
    private long _appends;
    private long _bytes;

    public JournalMeter()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Microsoft.Orleans"
                && instrument.Name is "orleans-journaling-storage-operations" or "orleans-journaling-storage-bytes")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag is { Key: "operation", Value: "append" })
                {
                    if (instrument.Name == "orleans-journaling-storage-operations")
                    {
                        Interlocked.Increment(ref _appends);
                    }
                    else
                    {
                        Interlocked.Add(ref _bytes, value);
                    }
                }
            }
        });
        _listener.Start();
    }

    public long Appends => Interlocked.Read(ref _appends);

    public long Bytes => Interlocked.Read(ref _bytes);

    public void Reset()
    {
        Interlocked.Exchange(ref _appends, 0);
        Interlocked.Exchange(ref _bytes, 0);
    }

    public void Dispose() => _listener.Dispose();
}
