using System.Threading.Channels;

namespace Simulation
{
    /// <summary>
    /// A connection's messages waiting to be sent, counted by number and by size (characters, from when a message is queued
    /// until it has been sent): neither many small ones nor a few big ones (a save file of most of a megabyte, asked for
    /// again and again by a page that never reads) may fill the server's memory. The connection's owner closes it once it
    /// holds more than it may (Overfull).
    /// </summary>
    internal sealed class Outbox
    {
        private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
        private long _chars;

        public ChannelReader<string> Reader => _channel.Reader;

        /// <summary>
        /// The messages waiting (not the one being sent)
        /// </summary>
        public int Count => _channel.Reader.Count;

        /// <summary>
        /// The characters of the messages waiting and the one being sent
        /// </summary>
        public long Chars => Interlocked.Read(ref _chars);

        /// <summary>
        /// Queues a message, or false once the outbox is complete
        /// </summary>
        public bool TryWrite(string message)
        {
            // Counted first, so a send that finishes at once never takes the count below zero
            Interlocked.Add(ref _chars, message.Length);
            if (_channel.Writer.TryWrite(message)) return true;
            Interlocked.Add(ref _chars, -message.Length);
            return false;
        }

        /// <summary>
        /// No more messages: the send loop ends once it has sent those waiting
        /// </summary>
        public void Complete() => _channel.Writer.TryComplete();

        /// <summary>
        /// A message has been sent (or dropped): it no longer counts
        /// </summary>
        public void Sent(string message) => Interlocked.Add(ref _chars, -message.Length);

        /// <summary>
        /// Whether more waits than the connection may hold: more messages or more characters
        /// </summary>
        public bool IsOverfull(int maxMessages, long maxChars) => Count > maxMessages || Chars > maxChars;
    }
}
