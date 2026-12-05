using System;

namespace OWSChat.Service
{
    public sealed class ChatSessionOptions
    {
        /// <summary>How often each stream re-reads its session and sanctions from Postgres.</summary>
        public TimeSpan RecheckInterval { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long one session-and-sanctions check may take, including the wait for a pooled connection, before
        /// it is cancelled in the database and counted as a failed lookup.
        /// </summary>
        public TimeSpan LookupTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How long a closing stream waits for a response write the peer is not reading before it resets
        /// the HTTP/2 stream, so the handler never returns with a write still in flight.
        /// </summary>
        public TimeSpan WriteDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);
    }
}
