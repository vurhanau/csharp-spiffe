using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FluentAssertions;
using Moq;
using Spiffe.Bundle.Jwt;
using Spiffe.Bundle.X509;
using Spiffe.Id;
using Spiffe.Ssl;
using Spiffe.Svid.X509;
using Spiffe.Tests.Helper;
using Spiffe.Util;
using Spiffe.WorkloadApi;

namespace Spiffe.Tests.Ssl;

public class TestSpiffeHttpHandler
{
    private static readonly TrustDomain s_td = TrustDomain.FromString("spiffe://example.test");

    private static readonly SpiffeId s_workloadId = SpiffeId.FromPath(s_td, "/workload");

    private static readonly SpiffeId s_serverId = SpiffeId.FromPath(s_td, "/server");

    private static readonly CA s_ca = CA.Create(s_td);

    [Fact]
    public void TestUpdatedEventFiresOnSourceUpdate()
    {
        using X509Source source = new(_ => s_ca.CreateX509Svid(s_workloadId));
        int updateCount = 0;
        source.Updated += () => updateCount++;

        source.SetX509Context(MakeContext());
        source.SetX509Context(MakeContext());

        updateCount.Should().Be(2);
    }

    [Fact]
    public void TestThrowingUpdatedSubscriberDoesNotPreventOtherSubscribers()
    {
        using X509Source source = new(_ => s_ca.CreateX509Svid(s_workloadId));
        int updateCount = 0;
        source.Updated += () => throw new InvalidOperationException();
        source.Updated += () => updateCount++;

        Action update = () => source.SetX509Context(MakeContext());

        update.Should().NotThrow();
        updateCount.Should().Be(1);
    }

    [Fact]
    public void TestUpdatedEventFiresAndIsolatesErrorsOnJwtAndBundleSources()
    {
        Mock<IWorkloadApiClient> client = new();
        using JwtSource jwtSource = new(client.Object);
        int jwtUpdates = 0;
        jwtSource.Updated += () => throw new InvalidOperationException();
        jwtSource.Updated += () => jwtUpdates++;

        JwtBundleSet jwtBundles = new(new Dictionary<TrustDomain, JwtBundle> { { s_td, new JwtBundle(s_td, new()) } });
        jwtSource.SetJwtBundleSet(jwtBundles);
        jwtUpdates.Should().Be(1);

        using BundleSource bundleSource = new();
        int bundleUpdates = 0;
        bundleSource.Updated += () => throw new InvalidOperationException();
        bundleSource.Updated += () => bundleUpdates++;

        bundleSource.SetX509Context(MakeContext());
        bundleSource.SetJwtBundles(jwtBundles);
        bundleUpdates.Should().Be(2);
    }

    [Fact]
    public void TestHandlerCreatedWithCurrentSvid()
    {
        using X509Source source = MakeInitializedSource();
        using SpiffeHttpHandler handler = new(source, Authorizers.AuthorizeAny());

        // Construction succeeds — the SVID was read and SslStreamCertificateContext was created
        handler.Should().NotBeNull();
    }

    [Fact]
    public void TestHandlerRefreshesOnSourceUpdate()
    {
        using X509Source source = MakeInitializedSource();
        using SpiffeHttpHandler handler = new(source, Authorizers.AuthorizeAny());
        RetiringInvoker first = handler.CurrentInvoker;

        source.SetX509Context(MakeContext());
        RetiringInvoker second = handler.CurrentInvoker;

        source.SetX509Context(MakeContext());
        RetiringInvoker third = handler.CurrentInvoker;

        second.Should().NotBeSameAs(first);
        third.Should().NotBeSameAs(second);
    }

    [Fact]
    public void TestHandlerDoesNotRefreshWhenSvidIsUnchanged()
    {
        using X509Source source = MakeInitializedSource();
        using SpiffeHttpHandler handler = new(source, Authorizers.AuthorizeAny());
        RetiringInvoker first = handler.CurrentInvoker;
        X509Context context = MakeContext();

        source.SetX509Context(context);
        RetiringInvoker second = handler.CurrentInvoker;
        source.SetX509Context(context);

        handler.CurrentInvoker.Should().BeSameAs(second);
        second.Should().NotBeSameAs(first);
    }

    [Fact]
    public void TestHandlerRefreshesWhenIntermediateChainChanges()
    {
        CA intermediate1 = s_ca.ChildCA();
        CA intermediate2 = s_ca.ChildCA();
        X509Svid svid1 = intermediate1.CreateX509Svid(s_workloadId);
        X509Certificate2Collection reChainedCerts = [svid1.Certificates[0], intermediate2.CreateX509Svid(s_workloadId).Certificates[1]];
        X509Svid svidSameLeafNewIntermediate = new(s_workloadId, reChainedCerts, string.Empty);
        X509BundleSet bundles = new(new() { { s_td, s_ca.X509Bundle() } });

        using X509Source source = new(svids => svids[0]);
        source.SetX509Context(new([svid1], bundles));
        using SpiffeHttpHandler handler = new(source, Authorizers.AuthorizeAny());
        RetiringInvoker first = handler.CurrentInvoker;

        source.SetX509Context(new([svidSameLeafNewIntermediate], bundles));

        handler.CurrentInvoker.Should().NotBeSameAs(first);
    }

    [Fact]
    public void TestConstructorPropagatesUninitializedAndDisposedSourceErrors()
    {
        using X509Source uninitialized = new(svids => svids[0]);
        Action fromUninitialized = () => _ = new SpiffeHttpHandler(uninitialized, Authorizers.AuthorizeAny());
        fromUninitialized.Should().Throw<InvalidOperationException>();

        X509Source disposed = MakeInitializedSource();
        disposed.Dispose();
        Action fromDisposed = () => _ = new SpiffeHttpHandler(disposed, Authorizers.AuthorizeAny());
        fromDisposed.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void TestDisposeCleansUpRetiringInvokers()
    {
        using X509Source source = MakeInitializedSource();
        SpiffeHttpHandler handler = new(source, Authorizers.AuthorizeAny());
        RetiringInvoker first = handler.CurrentInvoker;

        // Hold an active acquisition on the first invoker so Retire() keeps it alive.
        first.TryAcquire(default, out CancellationTokenSource linked).Should().BeTrue();
        using (linked)
        {
            source.SetX509Context(MakeContext());
            handler.RetiringCount.Should().Be(1);

            handler.Dispose();

            handler.RetiringCount.Should().Be(0);
            first.TryAcquire(default, out CancellationTokenSource _).Should().BeFalse();
        }
    }

    [Fact]
    public void TestDisposeUnsubscribesFromUpdated()
    {
        using X509Source source = MakeInitializedSource();
        SpiffeHttpHandler handler = new(source, Authorizers.AuthorizeAny());
        RetiringInvoker invokerBeforeDispose = handler.CurrentInvoker;
        handler.Dispose();

        source.SetX509Context(MakeContext());

        // Refresh must not have run: inner invoker unchanged after disposal
        handler.CurrentInvoker.Should().BeSameAs(invokerBeforeDispose);
    }

    [Fact]
    public async Task TestSendAsyncThrowsAfterDispose()
    {
        using X509Source source = MakeInitializedSource();
        SpiffeHttpHandler handler = new(source, Authorizers.AuthorizeAny());
        handler.Dispose();

        using HttpClient http = new(handler, disposeHandler: false);
        Func<Task> send = () => http.GetAsync("https://localhost");
        await send.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public void TestNullArgumentsThrow()
    {
        using X509Source source = MakeInitializedSource();
        Action nullSource = () => _ = new SpiffeHttpHandler(null!, Authorizers.AuthorizeAny());
        Action nullAuthorizer = () => _ = new SpiffeHttpHandler(source, null!);

        nullSource.Should().Throw<ArgumentNullException>().WithParameterName("source");
        nullAuthorizer.Should().Throw<ArgumentNullException>().WithParameterName("authorizer");
    }

    [Fact]
    public void TestInvalidDrainParametersThrow()
    {
        using X509Source source = MakeInitializedSource();
        Action negativeMinimum = () => _ = new SpiffeHttpHandler(source, Authorizers.AuthorizeAny(), TimeSpan.FromSeconds(-1));
        Action negativeMaximum = () => _ = new SpiffeHttpHandler(source, Authorizers.AuthorizeAny(), maxDrain: TimeSpan.FromSeconds(-1));
        Action minimumExceedsMaximum = () => _ = new SpiffeHttpHandler(source, Authorizers.AuthorizeAny(), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
        Action invalidLifetime = () => _ = new SpiffeHttpHandler(source, Authorizers.AuthorizeAny(), connectionLifetime: TimeSpan.FromSeconds(-2));
        Action infiniteLifetime = () =>
        {
            using SpiffeHttpHandler h = new(source, Authorizers.AuthorizeAny(), connectionLifetime: Timeout.InfiniteTimeSpan);
        };

        negativeMinimum.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("minDrain");
        negativeMaximum.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxDrain");
        minimumExceedsMaximum.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("minDrain");
        invalidLifetime.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("connectionLifetime");
        infiniteLifetime.Should().NotThrow();
    }

    [Fact]
    public async Task TestSourceWatcherContinuesRotatingWhenCreateAsyncContinuationBlocks()
    {
        X509Context first = MakeContext();
        X509Context second = MakeContext();
        using ManualResetEventSlim rotated = new(false);

        Mock<IWorkloadApiClient> client = new();
        client
            .Setup(c => c.WatchX509ContextAsync(It.IsAny<IWatcher<X509Context>>(), It.IsAny<CancellationToken>()))
            .Returns((IWatcher<X509Context> watcher, CancellationToken ct) =>
            {
                watcher.OnUpdate(first);

                // If Source._initialized ran continuations synchronously, the blocking wait below
                // would execute inline on this thread and prevent the second update from ever running.
                watcher.OnUpdate(second);
                return Task.CompletedTask;
            });

        using X509Source source = await X509Source.CreateAsync(client.Object, timeoutMillis: 5_000);
        source.Updated += () => rotated.Set();

        // Simulate synchronous hosting startup (e.g., app.Run()) right after CreateAsync completes.
        if (source.GetX509Svid().Certificates[0].Thumbprint != second.X509Svids[0].Certificates[0].Thumbprint)
        {
            rotated.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
        }

        source.GetX509Svid().Certificates[0].Thumbprint
            .Should().Be(second.X509Svids[0].Certificates[0].Thumbprint);
    }

    [Fact]
    public async Task TestEndToEndMtlsRotationWithIntermediateCa()
    {
        CA intermediateCa = s_ca.ChildCA();
        X509BundleSet bundles = new(new() { { s_td, s_ca.X509Bundle() } });

        using X509Svid clientSvid1 = CreateTlsReadySvid(intermediateCa, s_workloadId);
        using X509Svid serverSvid1 = CreateTlsReadySvid(intermediateCa, s_serverId);
        using X509Svid clientSvid2 = CreateTlsReadySvid(intermediateCa, s_workloadId);
        using X509Svid serverSvid2 = CreateTlsReadySvid(intermediateCa, s_serverId);
        using X509Source clientSource = new(svids => svids[0]);
        using X509Source serverSource = new(svids => svids[0]);
        clientSource.SetX509Context(new([clientSvid1], bundles));
        serverSource.SetX509Context(new([serverSvid1], bundles));

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using CancellationTokenSource serverCts = new();
        Task serverLoop = Task.Run(async () =>
        {
            while (!serverCts.Token.IsCancellationRequested)
            {
                TcpClient tcpClient;
                try
                {
                    tcpClient = await listener.AcceptTcpClientAsync(serverCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    using (tcpClient)
                    using (SslStream ssl = new(tcpClient.GetStream(), leaveInnerStreamOpen: false))
                    {
                        SslServerAuthenticationOptions serverOpts = SpiffeSslConfig.GetMtlsServerOptions(
                            serverSource,
                            Authorizers.AuthorizeId(s_workloadId));
                        await ssl.AuthenticateAsServerAsync(serverOpts, serverCts.Token);

                        byte[] reqBuf = new byte[1024];
                        _ = await ssl.ReadAsync(reqBuf, serverCts.Token);

                        using X509Certificate2 peerCert = new(ssl.RemoteCertificate!);
                        string peerThumbprint = peerCert.Thumbprint;
                        string serverThumbprint = serverSource.GetX509Svid().Certificates[0].Thumbprint;
                        string body = $"{peerThumbprint}|{serverThumbprint}";
                        string httpResp = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                        await ssl.WriteAsync(Encoding.ASCII.GetBytes(httpResp), serverCts.Token);
                        await ssl.FlushAsync(serverCts.Token);
                    }
                }
                catch (OperationCanceledException) when (serverCts.IsCancellationRequested)
                {
                    break;
                }
                catch (IOException) when (serverCts.IsCancellationRequested)
                {
                    break;
                }
            }
        });

        try
        {
            using SpiffeHttpHandler handler = new(
                clientSource,
                Authorizers.AuthorizeId(s_serverId),
                minDrain: TimeSpan.FromMilliseconds(50),
                maxDrain: TimeSpan.FromSeconds(5));
            using HttpClient http = new(handler);

            string response1 = await http.GetStringAsync($"https://127.0.0.1:{port}/");
            response1.Should().Be($"{clientSvid1.Certificates[0].Thumbprint}|{serverSvid1.Certificates[0].Thumbprint}");

            // Rotate both client and server SVIDs (signed by intermediate CA)
            clientSource.SetX509Context(new([clientSvid2], bundles));
            serverSource.SetX509Context(new([serverSvid2], bundles));

            string response2 = await http.GetStringAsync($"https://127.0.0.1:{port}/");
            response2.Should().Be($"{clientSvid2.Certificates[0].Thumbprint}|{serverSvid2.Certificates[0].Thumbprint}");
            response2.Should().NotBe(response1);
        }
        finally
        {
            await serverCts.CancelAsync();
            listener.Stop();
            await serverLoop;
        }
    }

    private static X509Svid CreateTlsReadySvid(CA ca, SpiffeId id)
    {
        X509Svid svid = ca.CreateX509Svid(id);

        // Match production (Convertor.ParseX509Svid): Windows Schannel requires persisted private keys.
        X509Certificate2 ephemeralLeaf = svid.Certificates[0];
        using ECDsa key = ephemeralLeaf.GetECDsaPrivateKey()!;
        byte[] pkcs8 = key.ExportPkcs8PrivateKey();
        using X509Certificate2 publicLeaf = Crypto.ParseCertificates(ephemeralLeaf.RawData)[0];
        svid.Certificates[0] = Crypto.GetCertificateWithPrivateKey(publicLeaf, pkcs8);
        ephemeralLeaf.Dispose();
        return svid;
    }

    private static X509Source MakeInitializedSource()
    {
        X509Source source = new(svids => svids[0]);
        source.SetX509Context(MakeContext());
        return source;
    }

    private static X509Context MakeContext()
    {
        X509Svid svid = s_ca.CreateX509Svid(s_workloadId);
        X509BundleSet bundles = new(new() { { s_td, s_ca.X509Bundle() } });
        return new([svid], bundles);
    }
}
