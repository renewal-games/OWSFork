using System;
using System.Threading.Tasks;
using OWSData.Models.StoredProcs;

namespace OWSData.Repositories.Interfaces
{
    public sealed record UserSessionGeneration(string Session, string User);

    /// <summary>
    /// Session cache for Valkey/Redis. Reads and writes degrade to the database on cache
    /// failure. Per-session invalidation throws if it cannot revoke a cached session;
    /// callers decide whether that makes their operation fail.
    /// </summary>
    public interface IUserSessionRepository
    {
        Task<GetUserSession> TryGetUserSession(Guid customerGuid, Guid userSessionGuid);

        /// <summary>
        /// The current session and user generations, without writing anything; null when it has none or
        /// the cache is unavailable. Take it before reading the session from the database and pass it
        /// to <see cref="SetUserSession"/>: every invalidation ends the generation, so a row read before
        /// an invalidation cannot be cached after it, however late its write arrives.
        /// </summary>
        Task<UserSessionGeneration> TryGetUserSessionGeneration(Guid customerGuid, Guid userSessionGuid);

        /// <summary>
        /// Starts missing generations for a session and its owner and returns both; null when the
        /// cache is unavailable. Call it only for a session the database has just confirmed is live, and
        /// read the row again afterwards: a row read before the generation existed must not be cached.
        /// </summary>
        Task<UserSessionGeneration> StartUserSessionGeneration(Guid customerGuid, Guid userSessionGuid, Guid? userGuid);

        /// <summary>
        /// Caches <paramref name="userSession"/> only while <paramref name="generation"/> matches both
        /// the session and its owner, and keeps both generations alive. A null generation caches nothing.
        /// </summary>
        Task SetUserSession(Guid customerGuid, Guid userSessionGuid, GetUserSession userSession, TimeSpan timeToLive, UserSessionGeneration generation);

        /// <summary>
        /// Evicts a session that is still live, ends its cache generation, and briefly blocks it from being
        /// re-cached, so its next read sees the change that was just committed.
        /// </summary>
        Task RemoveUserSession(Guid customerGuid, Guid userSessionGuid);

        /// <summary>
        /// Evicts a session that has ended for good, and blocks it from being re-cached for
        /// <paramref name="remainingLifetime"/>, so a reader that loaded the row before it ended cannot
        /// restore it however late that reader's write arrives. A lifetime shorter than the brief block
        /// of <see cref="RemoveUserSession"/> gets that block instead.
        /// </summary>
        Task RevokeUserSession(Guid customerGuid, Guid userSessionGuid, TimeSpan remainingLifetime);

        /// <summary>
        /// Ends the user generation even for sessions still being loaded. Evicts all cached
        /// sessions belonging to <paramref name="userGuid"/> and briefly blocks
        /// them from being re-cached, so a change to the user row (for example Role) is seen by the
        /// user's existing sessions on their next read instead of after the session TTL.
        /// </summary>
        Task RemoveUserSessionsForUser(Guid customerGuid, Guid userGuid);
    }
}
