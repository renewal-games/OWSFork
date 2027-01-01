using System;
using System.Collections.Generic;

namespace OWSData.Models.Composites
{
    /// <summary>
    /// What IUsersRepository.EndEarlierSessions did, decided in one database statement: whether the kept session was
    /// still live, and the earlier sessions it ended. Nothing is ended when the kept session is not live.
    /// </summary>
    public sealed class EarlierSessionsEnded
    {
        public bool KeptSessionLive { get; init; }
        public IReadOnlyList<Guid> Ended { get; init; } = Array.Empty<Guid>();
    }
}
