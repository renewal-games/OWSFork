using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using OWSData.Models;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;
using Serilog;

namespace OWSPublicAPI.Services
{
    /// <summary>
    /// Decides whether an account may play: an active ban refuses it, and so does maintenance for anyone below
    /// Moderator: ConsoleSettings logins_open=false, or a scheduled maintenance window that has started. The staff
    /// console sets all three.
    /// </summary>
    public class LoginGate
    {
        public const string MaintenanceMessage = "The servers are closed for maintenance. Try again later.";
        public const string UnavailableMessage = "Login service unavailable";
        public const string ReplacedMessage = "A newer login on this account replaced this one.";

        private static readonly (string Result, string Message) Replaced = ("session_replaced", ReplacedMessage);

        private readonly ISanctionsRepository _sanctions;
        private readonly IConsoleSettingsRepository _settings;
        private readonly IUsersRepository _users;

        public LoginGate(ISanctionsRepository sanctions, IConsoleSettingsRepository settings, IUsersRepository users)
        {
            _sanctions = sanctions;
            _settings = settings;
            _users = users;
        }

        /// <summary>
        /// Admits a session a login has just created, or refuses it. The login functions create the session without
        /// touching the account's earlier ones. A refused session is logged out and the earlier sessions stay, so a
        /// banned or maintenance-blocked login does not kick the account's live session. An admitted session ends
        /// the earlier ones, so the account keeps one session. A database error refuses the login as unavailable.
        /// A session that no longer resolves was ended by a newer login on the same account, which admitted first
        /// and deleted it; it is refused as replaced rather than reported as a login with a dead GUID.
        /// </summary>
        /// <returns>The refusal as (result, player message), or (null, null) when admitted.</returns>
        public async Task<(string Result, string Message)> AdmitNewSession(Guid customerGUID, Guid userSessionGUID)
        {
            (string Result, string Message) refusal;
            try
            {
                // This read goes to the database (GetUserSessionORM is never cached). A cached copy can outlive the
                // row: the newer login deletes it first and evicts the cache after, and a failed eviction is only
                // logged. Reading through the cache would also cache this session before the gate has admitted it.
                GetUserSession session = await _users.GetUserSessionORM(customerGUID, userSessionGUID);
                refusal = IsLive(session)
                    ? await RefusalForUser(customerGUID, session.UserGuid.Value, session.Role, checkMaintenance: true)
                    : Replaced;
                if (refusal.Result == null)
                {
                    // A newer login can end this session after the read above. EndEarlierSessions checks the session
                    // again in the statement that ends the earlier ones, and ends nothing if it is gone. Nothing after
                    // it may throw: once it commits the earlier sessions are gone, and refusing as unavailable would
                    // log out the only session the account has left.
                    if ((await _users.EndEarlierSessions(customerGUID, userSessionGUID)).KeptSessionLive)
                    {
                        return (null, null);
                    }
                    refusal = Replaced;
                }
            }
            catch (Exception ex)
            {
                // Fail closed, as the login functions did when they replaced the earlier sessions themselves.
                Log.Error(ex, "user_login could not admit session {Session}", GrpcSessionAuth.SessionTag(userSessionGUID));
                refusal = ("unavailable", UnavailableMessage);
            }

            // The session row already exists; end it so a refused login leaves no live session behind.
            await _users.Logout(customerGUID, userSessionGUID);
            return refusal;
        }

        private static bool IsLive(GetUserSession session) => session != null && session.UserGuid.HasValue;

        public async Task<(string Result, string Message)> RefusalForUser(Guid customerGUID, Guid userGUID, string role, bool checkMaintenance)
        {
            ActiveSanctions active = await _sanctions.GetActive(customerGUID, userGUID);
            if (active.Ban != null)
            {
                return ("banned", active.Ban.PlayerMessage());
            }

            string maintenance = checkMaintenance ? await MaintenanceRefusal(role) : null;
            return maintenance != null ? ("maintenance", maintenance) : (null, null);
        }

        /// <summary>The console's player cap for entering the world; 0 when off.</summary>
        public async Task<int> PlayerCap()
        {
            return ConsoleSettingValues.PlayerCap(await _settings.GetAll());
        }

        /// <summary>True while logins are closed for maintenance to this role (staff stay allowed).</summary>
        public async Task<bool> ClosedForMaintenance(string role)
        {
            return await MaintenanceRefusal(role) != null;
        }

        /// <summary>The message for a role that maintenance keeps out, or null.</summary>
        private async Task<string> MaintenanceRefusal(string role)
        {
            if (UserRoles.IsStaff(role))
            {
                return null;
            }
            IReadOnlyDictionary<string, string> settings = await _settings.GetAll();
            if (settings.TryGetValue(ConsoleSettingKeys.LoginsOpen, out string open) && string.Equals(open, "false", StringComparison.OrdinalIgnoreCase))
            {
                return MaintenanceMessage;
            }
            MaintenanceWindow window = ConsoleSettingValues.Maintenance(settings);
            return window != null && window.Started(DateTime.UtcNow) ? window.PlayerMessage() : null;
        }
    }
}
