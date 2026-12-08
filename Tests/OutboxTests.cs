using Simulation;
using System.Net.WebSockets;
using System.Text;

namespace Tests
{
    /// <summary>
    /// A connection's outbox: what waits to be sent counts by number and by size until it has been sent, so the server closes
    /// a connection that leaves too much unread, also a few big messages
    /// </summary>
    public class OutboxTests
    {
        [Fact]
        public void AnOutboxCountsItsMessagesAndTheirCharacters()
        {
            Outbox outbox = new();
            Assert.True(outbox.TryWrite("abc"));
            Assert.True(outbox.TryWrite(new string('x', 1000)));
            Assert.Equal(2, outbox.Count);
            Assert.Equal(1003, outbox.Chars);
            // Too many messages, or too many characters
            Assert.False(outbox.IsOverfull(2, 1003));
            Assert.True(outbox.IsOverfull(1, 1_000_000));
            Assert.True(outbox.IsOverfull(100, 1002));
            // A sent message no longer counts
            Assert.True(outbox.Reader.TryRead(out string? first));
            Assert.Equal(1003, outbox.Chars);
            outbox.Sent(first!);
            Assert.Equal(1000, outbox.Chars);
            Assert.False(outbox.IsOverfull(1, 1000));
            // Once complete, nothing more comes in and nothing more counts
            outbox.Complete();
            Assert.False(outbox.TryWrite("late"));
            Assert.Equal(1000, outbox.Chars);
        }

        /// <summary>
        /// A socket whose sends wait for the test to let them through, one at a time
        /// </summary>
        private sealed class HeldSocket : WebSocket
        {
            public readonly List<string> Sent = [];
            public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly SemaphoreSlim Sending = new(0);
            private WebSocketState _state = WebSocketState.Open;

            public override WebSocketCloseStatus? CloseStatus => null;
            public override string? CloseStatusDescription => null;
            public override WebSocketState State => _state;
            public override string? SubProtocol => null;
            public override void Abort() => _state = WebSocketState.Aborted;
            public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellation)
            {
                _state = WebSocketState.Closed;
                return Task.CompletedTask;
            }
            public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellation)
            {
                _state = WebSocketState.CloseSent;
                return Task.CompletedTask;
            }
            public override void Dispose() { }
            public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellation) => throw new NotSupportedException();
            public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken cancellation)
            {
                Sending.Release();
                await Release.Task.WaitAsync(cancellation);
                Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Sent.Add(Encoding.UTF8.GetString(buffer));
            }
        }

        [Fact]
        public async Task AMessageCountsUntilItHasBeenSent()
        {
            // A peer that doesn't read: the message in the socket still counts, so the outbox's size is what the server holds
            Outbox outbox = new();
            HeldSocket socket = new();
            using CancellationTokenSource closing = new();
            outbox.TryWrite(new string('a', 500));
            outbox.TryWrite(new string('b', 300));
            Task loop = SimulationServer.SendLoopAsync(socket, outbox, closing);
            await socket.Sending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, outbox.Count);
            Assert.Equal(800, outbox.Chars);
            socket.Release.SetResult();
            await socket.Sending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(300, outbox.Chars);
            outbox.Complete();
            socket.Release.SetResult();
            await loop.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, outbox.Chars);
            Assert.Equal([new string('a', 500), new string('b', 300)], socket.Sent);
        }
    }
}
