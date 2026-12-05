using System;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ChatServiceApp.Protos;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OWSChat.Service;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;
using Xunit;

namespace OWSTests.Grpc
{
    /// <summary>
    /// A revoked stream must not end its call while a response write is still in flight. Runs the real service
    /// over a loopback Kestrel HTTP/2 host with session auth on; one peer's response flushes are held open to
    /// stand in for a client that has stopped reading. Kestrel, as in production: a stream ends while its client's
    /// request body is still open, which the in-memory test server rejects.
    /// </summary>
    [Collection(SessionAuthEnvironmentCollection.Name)]
    public class ChatStreamDrainTests : IDisposable
    {
        private static readonly Method<ClientMessage, ServerMessage> ChatMethod = new(
            MethodType.DuplexStreaming,
            "Chat.ChatApp",
            "Chat",
            Marshallers.Create(m => m.ToByteArray(), ClientMessage.Parser.ParseFrom),
            Marshallers.Create(m => m.ToByteArray(), ServerMessage.Parser.ParseFrom));

        private readonly string _previous = Environment.GetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable);

        public ChatStreamDrainTests() => Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, "true");
        public void Dispose() => Environment.SetEnvironmentVariable(GrpcSessionAuth.RequireSessionAuthVariable, _previous);

        [Fact]
        public async Task RevokedStream_WaitsForTheInFlightWrite_ThenEndsUnauthenticated()
        {
            await using var chat = await DrainHarness.Start(TimeSpan.FromSeconds(30));
            // One at a time, so each stream's first message is its own echo.
            using var a = chat.Connect(chat.SessionA);
            await a.RequestStream.WriteAsync(new ClientMessage { PlayerName = "A" });
            await SendAndReadOwn(a, "a ready");
            using var b = chat.Connect(chat.SessionB);
            await b.RequestStream.WriteAsync(new ClientMessage { PlayerName = "B" });
            await SendAndReadOwn(b, "b ready");

            chat.Gate.Close();
            await a.RequestStream.WriteAsync(General("held"));
            await chat.Gate.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            chat.Sessions.Sessions.TryRemove(chat.SessionB, out _);
            // Many recheck intervals: the stream is revoked, but its handler is still waiting on the write.
            await Task.Delay(500);
            Assert.False(chat.Gate.HandlerEnded.Task.IsCompleted);

            chat.Gate.Open();
            Assert.True(await b.ResponseStream.MoveNext().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("held", b.ResponseStream.Current.Chat.Text);
            var error = await Assert.ThrowsAsync<RpcException>(() => b.ResponseStream.MoveNext().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
            await chat.Gate.HandlerEnded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(chat.Gate.FlushEndedSeq > 0 && chat.Gate.FlushEndedSeq < chat.Gate.HandlerEndedSeq);
        }

        [Fact]
        public async Task RevokedStream_WhosePeerNeverReads_IsResetBeforeTheHandlerReturns()
        {
            await using var chat = await DrainHarness.Start(TimeSpan.FromMilliseconds(300));
            // One at a time, so each stream's first message is its own echo.
            using var a = chat.Connect(chat.SessionA);
            await a.RequestStream.WriteAsync(new ClientMessage { PlayerName = "A" });
            await SendAndReadOwn(a, "a ready");
            using var b = chat.Connect(chat.SessionB);
            await b.RequestStream.WriteAsync(new ClientMessage { PlayerName = "B" });
            await SendAndReadOwn(b, "b ready");

            chat.Gate.Close();
            await a.RequestStream.WriteAsync(General("held"));
            await chat.Gate.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            chat.Sessions.Sessions.TryRemove(chat.SessionB, out _);
            await chat.Gate.HandlerEnded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The reset ended the held write first; the handler returned only after it.
            Assert.True(chat.Gate.FlushEndedSeq > 0 && chat.Gate.FlushEndedSeq < chat.Gate.HandlerEndedSeq);
            Assert.True(chat.Gate.Aborted);
        }

        private static async Task SendAndReadOwn(AsyncDuplexStreamingCall<ClientMessage, ServerMessage> call, string text)
        {
            await call.RequestStream.WriteAsync(General(text));
            Assert.True(await call.ResponseStream.MoveNext().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(text, call.ResponseStream.Current.Chat.Text);
        }

        private static ClientMessage General(string text) => new()
        {
            PlayerName = "Spoofed",
            MesssageType = ChatType.MessageTypeGeneral,
            Chat = new ClientMessageChat { Text = text }
        };

        private sealed class DrainHarness : IAsyncDisposable
        {
            private IHost _host;
            private GrpcChannel _channel;
            public Guid Customer { get; } = Guid.NewGuid();
            public Guid SessionA { get; } = Guid.NewGuid();
            public Guid SessionB { get; } = Guid.NewGuid();
            public FlushGate Gate { get; } = new();
            public ChatRoutingTests.SessionRepository Sessions { get; private set; }

            public static async Task<DrainHarness> Start(TimeSpan drainTimeout)
            {
                var harness = new DrainHarness();
                IUsersRepository users = DispatchProxy.Create<IUsersRepository, ChatRoutingTests.SessionRepository>();
                ISanctionsRepository sanctions = DispatchProxy.Create<ISanctionsRepository, ChatRoutingTests.SanctionsRepository>();
                harness.Sessions = (ChatRoutingTests.SessionRepository)(object)users;
                harness.Sessions.Sessions[harness.SessionA] = new GetUserSession { UserGuid = Guid.NewGuid(), SelectedCharacterName = "A" };
                harness.Sessions.Sessions[harness.SessionB] = new GetUserSession { UserGuid = Guid.NewGuid(), SelectedCharacterName = "B" };
                var service = new ChatService(users, sanctions, new ChatLogWriter(null), null,
                    Microsoft.Extensions.Options.Options.Create(new ChatSessionOptions
                    {
                        RecheckInterval = TimeSpan.FromMilliseconds(50),
                        WriteDrainTimeout = drainTimeout
                    }));

                string gated = harness.SessionB.ToString();
                harness._host = new HostBuilder()
                    .ConfigureWebHost(web => web
                        .UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2))
                        .ConfigureServices(services =>
                        {
                            services.AddRouting();
                            services.AddGrpc().AddServiceOptions<ChatService>(ChatService.ConfigureGrpc);
                            services.AddSingleton(service);
                        })
                        .Configure(app =>
                        {
                            app.Use(async (context, next) =>
                            {
                                if (context.Request.Headers[GrpcSessionAuth.UserSessionGuidHeader] != gated)
                                {
                                    await next();
                                    return;
                                }
                                var body = context.Features.Get<IHttpResponseBodyFeature>();
                                context.Features.Set<IHttpResponseBodyFeature>(new GatedBodyFeature(body, harness.Gate, context.RequestAborted));
                                try { await next(); }
                                finally { harness.Gate.EndHandler(); }
                            });
                            app.UseRouting();
                            app.UseEndpoints(endpoints => endpoints.MapGrpcService<ChatService>());
                        }))
                    .Build();
                await harness._host.StartAsync();
                var addresses = harness._host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
                harness._channel = GrpcChannel.ForAddress(addresses.Addresses.Single());
                return harness;
            }

            public AsyncDuplexStreamingCall<ClientMessage, ServerMessage> Connect(Guid session)
            {
                var headers = new Metadata
                {
                    { GrpcSessionAuth.CustomerGuidHeader, Customer.ToString() },
                    { GrpcSessionAuth.UserSessionGuidHeader, session.ToString() }
                };
                return _channel.CreateCallInvoker().AsyncDuplexStreamingCall(ChatMethod, null, new CallOptions(headers));
            }

            public async ValueTask DisposeAsync()
            {
                Gate.Open();
                _channel?.Dispose();
                if (_host != null)
                {
                    await _host.StopAsync(TimeSpan.FromSeconds(5));
                    _host.Dispose();
                }
            }
        }

        /// <summary>Holds the gated peer's response flushes until opened, or until its request is aborted.</summary>
        private sealed class FlushGate
        {
            private int _sequence;
            private volatile TaskCompletionSource _open = Completed();
            public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource HandlerEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int FlushEndedSeq;
            public int HandlerEndedSeq;
            public volatile bool Aborted;

            private static TaskCompletionSource Completed()
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                done.SetResult();
                return done;
            }

            public void Close() => _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            public void Open() => _open.TrySetResult();

            public async Task WaitOpen(CancellationToken aborted)
            {
                Task open = _open.Task;
                if (open.IsCompleted) return;
                Blocked.TrySetResult();
                try
                {
                    await open.WaitAsync(aborted);
                }
                catch (OperationCanceledException)
                {
                    Aborted = true;
                    throw new IOException("The request was aborted.");
                }
                finally
                {
                    FlushEndedSeq = Interlocked.Increment(ref _sequence);
                }
            }

            public void EndHandler()
            {
                HandlerEndedSeq = Interlocked.Increment(ref _sequence);
                HandlerEnded.TrySetResult();
            }
        }

        private sealed class GatedBodyFeature : IHttpResponseBodyFeature
        {
            private readonly IHttpResponseBodyFeature _inner;
            public GatedBodyFeature(IHttpResponseBodyFeature inner, FlushGate gate, CancellationToken aborted)
            {
                _inner = inner;
                Writer = new GatedPipeWriter(inner.Writer, gate, aborted);
            }
            public Stream Stream => _inner.Stream;
            public PipeWriter Writer { get; }
            public void DisableBuffering() => _inner.DisableBuffering();
            public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);
            public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
                => _inner.SendFileAsync(path, offset, count, cancellationToken);
            public Task CompleteAsync() => _inner.CompleteAsync();
        }

        private sealed class GatedPipeWriter : PipeWriter
        {
            private readonly PipeWriter _inner;
            private readonly FlushGate _gate;
            private readonly CancellationToken _aborted;
            public GatedPipeWriter(PipeWriter inner, FlushGate gate, CancellationToken aborted)
            {
                _inner = inner;
                _gate = gate;
                _aborted = aborted;
            }
            public override void Advance(int bytes) => _inner.Advance(bytes);
            public override Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);
            public override Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);
            public override void CancelPendingFlush() => _inner.CancelPendingFlush();
            public override void Complete(Exception exception = null) => _inner.Complete(exception);
            public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            {
                await _gate.WaitOpen(_aborted);
                return await _inner.FlushAsync(cancellationToken);
            }
        }
    }
}
