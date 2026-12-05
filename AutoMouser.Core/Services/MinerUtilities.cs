using System.Globalization;

namespace AutoMouser.Core.Services;

public static class MinerUtilities
{
    public const string CharsAscii = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    public const string CharsHexLower = "0123456789abcdef";

    public static string CreateNonce(string chars, int length)
    {
        return string.Create(length, chars, static (span, alphabet) =>
        {
            for (int i = 0; i < span.Length; i++)
            {
                span[i] = alphabet[Random.Shared.Next(alphabet.Length)];
            }
        });
    }

    public static DateTimeOffset ParseTimestamp(string iso)
    {
        return DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    public static IEnumerable<List<T>> ChunkList<T>(IEnumerable<T> source, int size)
    {
        var batch = new List<T>(size);
        foreach (var item in source)
        {
            batch.Add(item);
            if (batch.Count == size)
            {
                yield return batch;
                batch = new List<T>(size);
            }
        }
        if (batch.Count > 0)
            yield return batch;
    }
}

public sealed class ExponentialBackoff
{
    private readonly double _base;
    private readonly double _varianceMin;
    private readonly double _varianceMax;
    private readonly double _shift;
    private readonly double _maximum;

    public int Steps { get; private set; }

    public ExponentialBackoff(double @base = 2.0, double variance = 0.1, double shift = 0.0, double maximum = 300.0)
    {
        if (@base <= 1.0) throw new ArgumentOutOfRangeException(nameof(@base));
        _base = @base;
        _varianceMin = 1.0 - variance;
        _varianceMax = 1.0 + variance;
        _shift = shift;
        _maximum = maximum;
    }

    public double NextDelaySeconds()
    {
        double jitter = _varianceMin + Random.Shared.NextDouble() * (_varianceMax - _varianceMin);
        double val = Math.Pow(_base, Steps) * jitter + _shift;
        if (val > _maximum)
            return _maximum;
        Steps++;
        return val;
    }

    public void Reset() => Steps = 0;
}

public sealed class RateLimiter : IDisposable
{
    private readonly int _capacity;
    private readonly TimeSpan _window;
    private readonly SemaphoreSlim _semaphore;
    private readonly object _lock = new();
    private int _total;
    private int _concurrent;
    private Task? _resetTask;
    private readonly CancellationTokenSource _cts = new();

    public RateLimiter(int capacity, int windowSeconds)
    {
        _capacity = capacity;
        _window = TimeSpan.FromSeconds(windowSeconds);
        _semaphore = new SemaphoreSlim(capacity, capacity);
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken ct = default)
    {
        while (true)
        {
            await _semaphore.WaitAsync(ct);
            lock (_lock)
            {
                if (Math.Max(_total, _concurrent) < _capacity)
                {
                    _total++;
                    _concurrent++;
                    _resetTask ??= ResetAfterWindowAsync();
                    return new Releaser(this);
                }
            }
            _semaphore.Release();
            await Task.Delay(100, ct);
        }
    }

    private async Task ResetAfterWindowAsync()
    {
        try
        {
            await Task.Delay(_window, _cts.Token);
            lock (_lock)
            {
                _total = 0;
                _resetTask = null;
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Release()
    {
        lock (_lock)
        {
            _concurrent = Math.Max(0, _concurrent - 1);
        }
        _semaphore.Release();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _semaphore.Dispose();
    }

    private sealed class Releaser : IDisposable
    {
        private RateLimiter? _owner;
        public Releaser(RateLimiter owner) => _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}

public sealed class AwaitableValue<T> where T : class
{
    private readonly object _lock = new();
    private T? _value;
    private TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool HasValue
    {
        get { lock (_lock) return _value is not null; }
    }

    public T? GetOrDefault(T? fallback = null)
    {
        lock (_lock) return _value ?? fallback;
    }

    public Task<T> GetAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_value is not null)
                return Task.FromResult(_value);
            return _tcs.Task.WaitAsync(ct);
        }
    }

    public void Set(T value)
    {
        TaskCompletionSource<T> tcs;
        lock (_lock)
        {
            _value = value;
            tcs = _tcs;
        }
        tcs.TrySetResult(value);
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (_value is not null)
            {
                _value = null;
                _tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }
}

public sealed class SingleInstanceLock : IDisposable
{
    private FileStream? _stream;

    public bool TryAcquire(string lockFilePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(lockFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _stream = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}
