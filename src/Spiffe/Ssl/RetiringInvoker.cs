using System.Net;
using System.Net.Http;

namespace Spiffe.Ssl;

internal sealed class RetiringInvoker : IDisposable
{
    private static readonly TimeSpan s_maxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly HttpMessageInvoker _inner;

    private readonly Action<RetiringInvoker>? _onDisposed;

    private readonly CancellationTokenSource _abort = new();

    private readonly object _lock = new();

    private Timer? _retirementTimer;

    private int _outstanding;

    private bool _retiring;

    private bool _disposed;

    internal RetiringInvoker(
        HttpMessageInvoker inner,
        DateTimeOffset credentialExpiry,
        Action<RetiringInvoker>? onDisposed = null)
    {
        _inner = inner;
        CredentialExpiry = credentialExpiry;
        _onDisposed = onDisposed;
    }

    internal DateTimeOffset CredentialExpiry { get; }

    internal bool TryAcquire(CancellationToken cancellationToken, out CancellationTokenSource? linkedCts)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                linkedCts = null;
                return false;
            }

            _outstanding++;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abort.Token);
            return true;
        }
    }

    internal Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!TryAcquire(cancellationToken, out CancellationTokenSource? linkedCts))
        {
            throw new ObjectDisposedException(nameof(RetiringInvoker));
        }

        return SendAcquiredAsync(request, linkedCts!);
    }

    internal async Task<HttpResponseMessage> SendAcquiredAsync(HttpRequestMessage request, CancellationTokenSource linkedCts)
    {
        using (linkedCts)
        {
            try
            {
                HttpResponseMessage response = await _inner.SendAsync(request, linkedCts.Token).ConfigureAwait(false);
                try
                {
                    if (response.Content is not null)
                    {
                        response.Content = new TrackedContent(response.Content, Release);
                    }
                    else
                    {
                        Release();
                    }

                    return response;
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }
            catch
            {
                Release();
                throw;
            }
        }
    }

    internal void Retire(DateTimeOffset deadline, TimeSpan minGrace)
    {
        bool dispose;
        lock (_lock)
        {
            if (_retiring || _disposed)
            {
                return;
            }

            _retiring = true;
            dispose = _outstanding == 0;
            if (!dispose)
            {
                TimeSpan delay = deadline - DateTimeOffset.UtcNow;
                if (delay < minGrace)
                {
                    delay = minGrace;
                }

                if (delay > s_maxTimerDelay)
                {
                    delay = s_maxTimerDelay;
                }

                _retirementTimer = new Timer(
                    static state => ((RetiringInvoker)state!).Dispose(),
                    this,
                    delay,
                    Timeout.InfiniteTimeSpan);
            }
        }

        if (dispose)
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            timer = _retirementTimer;
            _retirementTimer = null;
        }

        timer?.Dispose();
        try
        {
            _abort.Cancel();
        }
        catch (AggregateException exception)
        {
            // Ignore cancellation callback errors so disposal always completes.
            System.Diagnostics.Debug.WriteLine(exception);
        }
        finally
        {
            _abort.Dispose();
            _inner.Dispose();
            _onDisposed?.Invoke(this);
        }
    }

    private void Release()
    {
        bool dispose;
        lock (_lock)
        {
            _outstanding--;
            dispose = _retiring && _outstanding == 0;
        }

        if (dispose)
        {
            Dispose();
        }
    }

    private sealed class TrackedContent : HttpContent
    {
        private readonly HttpContent _inner;

        private readonly Action _release;

        private int _released;

        internal TrackedContent(HttpContent inner, Action release)
        {
            _inner = inner;
            _release = release;
            foreach (KeyValuePair<string, IEnumerable<string>> header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength is long contentLength)
            {
                length = contentLength;
                return true;
            }

            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            try
            {
                await _inner.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Release();
                throw;
            }
        }

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
        {
            try
            {
                return _inner.ReadAsStream(cancellationToken);
            }
            catch
            {
                Release();
                throw;
            }
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Release();
                throw;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                Release();
            }

            base.Dispose(disposing);
        }

        private void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _release();
            }
        }
    }
}
