using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Grpc;
using OWSShared.Implementations;
using OWSShared.Interfaces;
using Serilog;

namespace OWSPublicAPI.Requests.Users
{
    public class LoginAndCreateSessionRequest : IRequestHandler<LoginAndCreateSessionRequest, IActionResult>, IRequest
    {
        // Legacy md5-crypt passwords can exceed registration's 72-byte bcrypt limit.
        private const int MaxLoginPasswordLength = 1024;
        private const string InvalidCredentials = "Invalid email or password";

        public string Email { get; set; }
        public string Password { get; set; }

        private PlayerLoginAndCreateSession output;
        private Guid customerGUID;
        private IUsersRepository usersRepository;
        private IAuditRepository auditRepository;
        private Services.LoginGate loginGate;

        public void SetData(IUsersRepository usersRepository, IHeaderCustomerGUID customerGuid, IAuditRepository auditRepository, Services.LoginGate loginGate)
        {
            this.loginGate = loginGate;
            //CustomerGUID = new Guid("56FB0902-6FE7-4BFE-B680-E3C8E497F016");
            this.customerGUID = customerGuid.CustomerGUID;
            this.usersRepository = usersRepository;
            this.auditRepository = auditRepository;
        }

        public async Task<IActionResult> Handle()
        {
            // Trim spaces only, as the login function's TRIM() does.
            string email = Email?.Trim(' ');
            if (email?.Length > DefaultPublicAPIInputValidation.MaxEmailLength || Password?.Length > MaxLoginPasswordLength)
            {
                // Refused before any database work, so there is a log line but no audit row. Never log the submitted values.
                Log.Information("user_login {Method} {Result}", "password", "oversized");
                return new OkObjectResult(new PlayerLoginAndCreateSession { Authenticated = false, ErrorMessage = InvalidCredentials });
            }

            try
            {
                output = await usersRepository.LoginAndCreateSession(customerGUID, email, Password, false);
            }
            catch (Exception ex)
            {
                // A database error answers like any other unavailable login instead of an empty 500.
                Log.Error(ex, "user_login {Method} failed in the database", "password");
                output = null;
            }

            if (output == null)
            {
                output = new PlayerLoginAndCreateSession
                {
                    Authenticated = false,
                    ErrorMessage = "Login service unavailable"
                };
            }

            bool loggedIn = output.Authenticated && output.UserSessionGuid.HasValue && output.UserSessionGuid != Guid.Empty;
            if (!loggedIn && string.IsNullOrWhiteSpace(output.ErrorMessage))
            {
                output.ErrorMessage = InvalidCredentials;
            }

            string result = loggedIn ? "ok" : "refused";
            if (loggedIn)
            {
                (string refusal, string message) = await loginGate.AdmitNewSession(customerGUID, output.UserSessionGuid.Value);
                if (refusal != null)
                {
                    output = new PlayerLoginAndCreateSession { Authenticated = false, UserSessionGuid = Guid.Empty, ErrorMessage = message };
                    result = refusal;
                }
            }

            // No email in the log, which leaves the box; the audit row, in our own database, keeps it.
            // Neither gets the session GUID: it is a bearer credential, and every moderator can read the audit log.
            string session = GrpcSessionAuth.SessionTag(output.UserSessionGuid.GetValueOrDefault());
            Log.Information("user_login {Method} {Result} session {Session}", "password", result, session);
            await auditRepository.Add(customerGUID, "publicapi", email, "user_login", "password",
                new { method = "password", result, session, sessionHash = GrpcSessionAuth.SessionHash(output.UserSessionGuid.GetValueOrDefault()) });
            return new OkObjectResult(output);
        }
    }
}
