using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace CloudSwitch.Persistence.Diagnostics;

public sealed class CloudSwitchMetrics : IDisposable
{
    private const string RequestDurationName = "cloudswitch_http_request_duration_milliseconds";
    private const string JobDurationName = "cloudswitch_job_duration_milliseconds";
    private const string OutboxLagName = "cloudswitch_outbox_lag_milliseconds";
    private static readonly HashSet<string> DurationNames = new(StringComparer.Ordinal)
    {
        RequestDurationName, JobDurationName, OutboxLagName
    };
    private readonly Meter meter = new("CloudSwitch");
    private readonly Counter<long> requests;
    private readonly Counter<long> requestErrors;
    private readonly Histogram<double> requestDuration;
    private readonly Histogram<double> jobDuration;
    private readonly Histogram<double> outboxLag;
    private readonly Counter<long> recoveryAttempts;
    private readonly Counter<long> probeFailures;
    private readonly Counter<long> uncertainCutovers;
    private readonly MeterListener listener;
    private readonly Dictionary<string, Dictionary<string, MutableSample>> samples = new(StringComparer.Ordinal);
    private readonly object sync = new();

    public CloudSwitchMetrics()
    {
        requests = meter.CreateCounter<long>("cloudswitch_http_requests_total");
        requestErrors = meter.CreateCounter<long>("cloudswitch_http_errors_total");
        requestDuration = meter.CreateHistogram<double>(RequestDurationName);
        jobDuration = meter.CreateHistogram<double>(JobDurationName);
        outboxLag = meter.CreateHistogram<double>(OutboxLagName);
        recoveryAttempts = meter.CreateCounter<long>("cloudswitch_recovery_attempts_total");
        probeFailures = meter.CreateCounter<long>("cloudswitch_probe_failures_total");
        uncertainCutovers = meter.CreateCounter<long>("cloudswitch_uncertain_cutovers_total");
        listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(Record);
        listener.SetMeasurementEventCallback<double>(Record);
        listener.Start();
    }

    public void ObserveHttpRequest(string method, string route, int statusCode, TimeSpan duration)
    {
        var tags = new TagList { { "method", method }, { "route", route }, { "status", statusCode } };
        requests.Add(1, tags);
        requestDuration.Record(duration.TotalMilliseconds, tags);
        if (statusCode >= 400)
            requestErrors.Add(1, tags);
    }

    public void ObserveJobExecution(string status, string phase, TimeSpan duration)
    {
        var tags = new TagList { { "status", status }, { "phase", phase } };
        jobDuration.Record(duration.TotalMilliseconds, tags);
    }

    public void ObserveRecoveryAttempt()
        => recoveryAttempts.Add(1);

    public void ObserveProbeFailure(string category)
        => probeFailures.Add(1, new TagList { { "category", category } });

    public void ObserveUncertainCutover()
        => uncertainCutovers.Add(1);

    public void ObserveOutboxLag(TimeSpan lag)
        => outboxLag.Record(Math.Max(0, lag.TotalMilliseconds));

    public void SetTasksPending(long count)
        => SetGauge("cloudswitch_tasks_pending_total", count, []);

    public void SetQueueLength(string queue, long count)
        => SetGauge("cloudswitch_queue_messages", count, [new KeyValuePair<string, object?>("queue", queue)]);

    public string ExportPrometheus()
    {
        Dictionary<string, Sample[]> snapshot;
        lock (sync)
        {
            snapshot = samples.ToDictionary(metric => metric.Key,
                metric => metric.Value.Values.Select(sample => new Sample(sample.Labels, sample.Value)).ToArray(),
                StringComparer.Ordinal);
        }

        var output = new StringBuilder();
        foreach (var metric in snapshot.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            output.Append("# TYPE ").Append(metric.Key).Append(' ')
                .AppendLine(IsCounter(metric.Key) ? "counter" : "gauge");
            foreach (var sample in metric.Value.OrderBy(item => item.Labels, StringComparer.Ordinal))
            {
                output.Append(metric.Key);
                if (sample.Labels.Length > 0)
                    output.Append('{').Append(sample.Labels).Append('}');
                output.Append(' ').AppendLine(sample.Value.ToString("R", CultureInfo.InvariantCulture));
            }
        }
        return output.ToString();
    }

    private void SetGauge(string name, double value, KeyValuePair<string, object?>[] tags)
    {
        var (key, labels) = Labels(tags);
        lock (sync)
        {
            if (!samples.TryGetValue(name, out var values))
            {
                values = new Dictionary<string, MutableSample>(StringComparer.Ordinal);
                samples.Add(name, values);
            }
            if (values.TryGetValue(key, out var sample))
                sample.Value = value;
            else
                values.Add(key, new MutableSample(labels, value));
        }
    }

    private void Record(Instrument instrument, long measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        => Add(instrument.Name, measurement, tags);

    private void Record(Instrument instrument, double measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (DurationNames.Contains(instrument.Name))
        {
            Add(RequestDurationName + "_sum", measurement, tags);
            Add(RequestDurationName + "_count", 1, tags);
        }
        else
        {
            Add(instrument.Name, measurement, tags);
        }
    }

    private void Add(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var (key, labels) = Labels(tags);
        lock (sync)
        {
            if (!samples.TryGetValue(name, out var values))
            {
                values = new Dictionary<string, MutableSample>(StringComparer.Ordinal);
                samples.Add(name, values);
            }
            if (values.TryGetValue(key, out var sample))
                sample.Value += value;
            else
                values.Add(key, new MutableSample(labels, value));
        }
    }

    private static (string Key, string Labels) Labels(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var pairs = tags.ToArray().OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, Value: FormatValue(pair.Value))).ToArray();
        return (string.Join('\u001f', pairs.Select(pair => pair.Key + "=" + pair.Value)),
            string.Join(',', pairs.Select(pair => pair.Key + "=\"" + Escape(pair.Value) + "\"")));
    }

    private static string FormatValue(object? value)
        => value is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : value?.ToString() ?? "";

    private static string Escape(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static bool IsCounter(string name)
        => name.EndsWith("_total", StringComparison.Ordinal) || name.EndsWith("_sum", StringComparison.Ordinal)
            || name.EndsWith("_count", StringComparison.Ordinal);

    public void Dispose()
    {
        listener.Dispose();
        meter.Dispose();
    }

    private sealed class MutableSample(string labels, double value)
    {
        public string Labels { get; } = labels;
        public double Value { get; set; } = value;
    }

    private sealed record Sample(string Labels, double Value);
}
