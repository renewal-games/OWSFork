using Grpc.Core;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PartyServiceApp.Protos;
using OWSData.Repositories.Interfaces;
using OWSShared.Interfaces;
using OWSShared.Grpc;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using OWSParty.Requests.Party;

namespace OWSParty.Service
{
    public class PartyService : PartyApp.PartyAppBase
    {
        public static ConcurrentDictionary<string, ClientInfo> _partyClients = new ConcurrentDictionary<string, ClientInfo>(StringComparer.OrdinalIgnoreCase);

        private const string SnapshotHeader = "party-snapshot-v1";
        private const string FormRecoveryHeader = "party-form-recovery-v1";
        private const string MutationIdHeader = "party-mutation-id";
        private const string RegistrationHeader = "party-mutation-registration";
        private const string InviteeRegistrationHeader = "party-invitee-registration";

        private readonly ICharactersRepository _charactersRepository;
        private readonly IUsersRepository _usersRepository;
        private readonly IHeaderCustomerGUID _customerGuid;
        private readonly ILogger<PartyService> _logger;

        public PartyService(ICharactersRepository charactersRepository,
            IUsersRepository usersRepository,
            IHeaderCustomerGUID customerGuid,
            ILogger<PartyService> logger)
        {
            _charactersRepository = charactersRepository;
            _usersRepository = usersRepository;
            _customerGuid = customerGuid;
            _logger = logger;
        }

        public override async Task RegisterParty(PartyRegister request, IServerStreamWriter<PartyToSend> responseStream, ServerCallContext context)
        {
            // Bound concurrent party streams (each holds a long-lived registration).
            using GrpcStreamGuard.ConnectionLease lease = GrpcStreamGuard.TryAcquireConnection();
            if (lease == null)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "Party connection limit reached."));
            }

            if (!Guid.TryParse(request.CustomerGuid, out Guid parsedCustomerGuid) || parsedCustomerGuid == Guid.Empty)
            {
                return;
            }

            string id = request.UserId;
            string userName = request.UserName?.Trim();

            if (string.IsNullOrWhiteSpace(userName))
            {
                return;
            }

            Guid? mutationId = ReadGuidHeader(context, MutationIdHeader);
            Guid? registration = ReadGuidHeader(context, RegistrationHeader);
            bool usesSnapshots = context.RequestHeaders.FirstOrDefault(entry => entry.Key == SnapshotHeader)?.Value == "1";
            bool recoversForms = context.RequestHeaders.FirstOrDefault(entry => entry.Key == FormRecoveryHeader)?.Value == "1";
            if (recoversForms && !registration.HasValue)
            {
                ThrowInvalidArgument("Party form recovery requires a registration.");
            }
            if ((mutationId.HasValue || registration.HasValue) && !usesSnapshots)
            {
                ThrowInvalidArgument("Party mutation recovery requires snapshot support.");
            }

            bool sessionAuthorized = GrpcSessionAuth.IsRequired || mutationId.HasValue || registration.HasValue;
            if (sessionAuthorized)
            {
                (userName, GrpcSessionAuth.RejectCause? cause) = await GetAuthorizedCharacter(context, parsedCustomerGuid, userName);
                if (userName == null)
                {
                    GrpcSessionAuth.LogRejected(context, "party", cause);
                    throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session for party registration."));
                }
            }

            long registrationOrder = 0;
            if (registration.HasValue)
            {
                registrationOrder = await _charactersRepository.RegisterPartyMutationParticipant(
                    parsedCustomerGuid, userName, registration.Value, context.CancellationToken);
                if (registrationOrder == 0)
                {
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "A newer party registration is active."));
                }
            }

            var clientInfo = new ClientInfo
            {
                RegistrationOrder = registrationOrder,
                Registration = registration,
                Id = id,
                UserName = userName,
                ServerStreamWriter = responseStream,
                ReadCurrentRoster = usesSnapshots
                    ? cancel => _charactersRepository.GetInitialPartySettings(parsedCustomerGuid, userName, cancel)
                    : null
            };
            // Ends with the call, a failed delivery, or a recheck that finds the session no longer selects this character.
            using var cancellation = context.CancellationToken.Register(clientInfo.EndRegistration);
            CancellationToken ended = clientInfo.RegistrationEnded;
            context.CancellationToken.ThrowIfCancellationRequested();
            ClientInfo active = _partyClients.AddOrUpdate(userName, clientInfo, (_, current) =>
                registrationOrder != 0 && current.RegistrationOrder > registrationOrder ? current : clientInfo);
            if (active != clientInfo)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "A newer party registration is active."));
            }

            Task<GrpcSessionAuth.RejectCause?> sessionCheck = sessionAuthorized
                ? CheckSessionLifetime(context, parsedCustomerGuid, clientInfo)
                : Task.FromResult<GrpcSessionAuth.RejectCause?>(null);
            GrpcSessionAuth.RejectCause? invalidSession;
            try
            {
                // Startup reads stop with the registration: ending it while one is pending cancels its database
                // command, and nothing it returns is written. The reads are awaited to the end rather than
                // abandoned, so the database work stays under this call's connection lease until it exits.
                PartyAction snapshotAction = PartyAction.MessageTypeInitialRestore;
                if (mutationId.HasValue)
                {
                    bool committed = await _charactersRepository.ResolvePartyMutation(
                        parsedCustomerGuid, mutationId.Value, userName, ended);
                    snapshotAction = committed ? PartyAction.MessageTypeMutationCommitted : PartyAction.MessageTypeMutationCanceled;
                }

                PartyToSend party;
                do
                {
                    ended.ThrowIfCancellationRequested();
                    party = await _charactersRepository.GetInitialPartySettings(parsedCustomerGuid, userName, ended);
                }
                while (!clientInfo.TryFinishSnapshot());

                clientInfo.SetRoster(party);
                if (usesSnapshots)
                {
                    party ??= new PartyToSend { CustomerGuid = parsedCustomerGuid.ToString() };
                    party.PartyAction = snapshotAction;
                    await WriteStartup(party);
                }
                else if (party != null && party.PartyMembers.Count != 0)
                {
                    await WriteStartup(party);
                }

                if (recoversForms)
                {
                    ended.ThrowIfCancellationRequested();
                    foreach (Guid canceled in await _charactersRepository.GetCanceledPartyFormCreates(
                        parsedCustomerGuid, userName, registration.Value, ended))
                    {
                        await WriteStartup(new PartyToSend
                        {
                            CustomerGuid = parsedCustomerGuid.ToString(),
                            PartyAction = PartyAction.MessageTypeFormCanceled,
                            PartyInfo = new PartyInfo { PartyGuid = canceled.ToString() }
                        }).WaitAsync(ended);
                    }
                }

                Task WriteStartup(PartyToSend message)
                {
                    ended.ThrowIfCancellationRequested();
                    return responseStream.WriteAsync(message).WaitAsync(ended);
                }

                clientInfo.ReleaseSnapshotWriter();
                await Task.Delay(Timeout.Infinite, ended);
            }
            catch (Exception) when (ended.IsCancellationRequested)
            {
                // The registration ended; a startup read cut short by that cancellation can fail with its own
                // error, which no longer matters.
            }
            finally
            {
                // Drop only this registration, so a replacement registered under the same name stays.
                ((ICollection<KeyValuePair<string, ClientInfo>>)_partyClients).Remove(new(userName, clientInfo));
                clientInfo.EndRegistration();
                invalidSession = await sessionCheck;
            }

            if (invalidSession.HasValue)
            {
                GrpcSessionAuth.LogRejected(context, "party", invalidSession);
                throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session for party registration."));
            }
        }

        /// <summary>How often an open party stream re-reads its session. Tests shorten it.</summary>
        protected virtual TimeSpan SessionRecheckInterval => TimeSpan.FromSeconds(30);

        // Re-runs the registration check until the stream ends. Returns the refusing check, after ending
        // the registration, once the session is gone or selects another character; null when the stream ended first.
        private async Task<GrpcSessionAuth.RejectCause?> CheckSessionLifetime(ServerCallContext context, Guid customerGuid,
            ClientInfo client)
        {
            CancellationToken cancellationToken = client.RegistrationEnded;
            try
            {
                while (true)
                {
                    await Task.Delay(SessionRecheckInterval, cancellationToken);

                    string authorizedName;
                    GrpcSessionAuth.RejectCause? cause;
                    try
                    {
                        (authorizedName, cause) = await GetAuthorizedCharacter(context, customerGuid, client.UserName)
                            .WaitAsync(cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        // Keep the stream open during a database failure and retry on the next check.
                        cancellationToken.ThrowIfCancellationRequested();
                        _logger.LogDebug(ex, "Party session recheck for {CharName} failed; keeping the stream open.", client.UserName);
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (authorizedName != null)
                    {
                        continue;
                    }

                    client.EndRegistration();
                    return cause ?? GrpcSessionAuth.RejectCause.SessionMissingOrExpired;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        // Returns the session's character name, or null and the check that refused it.
        private async Task<(string Name, GrpcSessionAuth.RejectCause? Cause)> GetAuthorizedCharacter(ServerCallContext context, Guid requestCustomerGuid, string userName)
        {
            if (!GrpcSessionAuth.TryReadCredentials(context, out Guid metaCustomerGuid, out Guid userSessionGuid))
            {
                return (null, GrpcSessionAuth.RejectCause.NoCredentials);
            }

            // The credential's customer must match the one the registration claims.
            if (metaCustomerGuid != requestCustomerGuid)
            {
                return (null, GrpcSessionAuth.RejectCause.CustomerMismatch);
            }

            var session = await _usersRepository.GetUserSession(metaCustomerGuid, userSessionGuid);
            if (session == null || !session.UserGuid.HasValue)
            {
                return (null, GrpcSessionAuth.RejectCause.SessionMissingOrExpired);
            }

            // Bind the stream identity to the session: the registering character must be the
            // session's selected character, so a valid session can't register as someone else.
            string selectedName = session.SelectedCharacterName?.Trim();
            return string.Equals(selectedName, userName, StringComparison.OrdinalIgnoreCase)
                ? (selectedName, null)
                : (null, GrpcSessionAuth.RejectCause.CharacterMismatch);
        }

        private static Guid? ReadGuidHeader(ServerCallContext context, string header)
        {
            string value = context.RequestHeaders.FirstOrDefault(entry => entry.Key == header)?.Value;
            if (value == null)
            {
                return null;
            }
            if (!Guid.TryParse(value, out Guid id) || id == Guid.Empty)
            {
                ThrowInvalidArgument($"A valid GUID is required in {header}.");
            }
            return id;
        }

        public override async Task<Empty> SendPartyMsg(PartyToSend request, ServerCallContext context)
        {
            if (request == null)
            {
                ThrowInvalidArgument("Party request is required.");
            }

            Guid? mutationId = ReadGuidHeader(context, MutationIdHeader);
            Guid? actorRegistration = ReadGuidHeader(context, RegistrationHeader);
            Guid? inviteeRegistration = ReadGuidHeader(context, InviteeRegistrationHeader);
            bool isMemberStatus = request.PartyAction == PartyAction.MessageTypeMemberStatus;
            if ((!mutationId.HasValue && actorRegistration.HasValue && !isMemberStatus)
                || (!actorRegistration.HasValue && inviteeRegistration.HasValue))
            {
                ThrowInvalidArgument("Party registration requires a mutation ID and an acting participant.");
            }
            bool isFormControl = request.PartyAction is PartyAction.MessageTypeFormPrepare or PartyAction.MessageTypeFormAcknowledge;
            bool requiresFormIntent = context.RequestHeaders.FirstOrDefault(entry => entry.Key == FormRecoveryHeader)?.Value == "1";
            if (requiresFormIntent && request.PartyAction != PartyAction.MessageTypeCreate)
            {
                ThrowInvalidArgument("A party form intent applies to create.");
            }
            if (isFormControl || requiresFormIntent)
            {
                if (!mutationId.HasValue || !actorRegistration.HasValue || inviteeRegistration.HasValue
                    || request.PartyMembers.Count != 1 || !request.PartyMembers[0].PartyLeader)
                {
                    ThrowInvalidArgument("Party form recovery requires one registered participant and a mutation ID.");
                }
            }
            if (!isFormControl && mutationId.HasValue
                && request.PartyAction is not (PartyAction.MessageTypeCreate or PartyAction.MessageTypeAdd))
            {
                ThrowInvalidArgument("Party mutation IDs apply to create, add, and form recovery.");
            }

            if (GrpcSessionAuth.IsRequired || mutationId.HasValue)
            {
                Guid.TryParse(request.CustomerGuid, out Guid requestCustomerGuid);
                PartyMemberInfo actor = GetActingCharacter(request);
                string actorName = actor?.CharName?.Trim();
                (string authorizedName, GrpcSessionAuth.RejectCause? cause) = string.IsNullOrWhiteSpace(actorName)
                    ? (null, GrpcSessionAuth.RejectCause.NoActor)
                    : await GetAuthorizedCharacter(context, requestCustomerGuid, actorName);
                if (authorizedName == null)
                {
                    GrpcSessionAuth.LogRejected(context, "party", cause);
                    throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session for party action."));
                }

                // Bind the actor to the session identity before dispatching the action.
                actor.CharName = authorizedName;
                actor.CharGuid = string.Empty;
            }

            switch (request.PartyAction)
            {
                case PartyAction.MessageTypeAsk:
                    await ExecutePartyAction(request.PartyAction, () => HandleAsk(request));
                    break;

                case PartyAction.MessageTypeCreate:
                case PartyAction.MessageTypeAdd:
                    await ExecutePartyAction(request.PartyAction,
                        () => HandleCreateOrAdd(request, mutationId, actorRegistration, inviteeRegistration, requiresFormIntent));
                    break;

                case PartyAction.MessageTypeFormPrepare:
                    await ExecutePartyAction(request.PartyAction, () => _charactersRepository.PreparePartyFormCreate(
                        ValidateCustomerGuid(request), request.PartyMembers[0].CharName, actorRegistration.Value, mutationId.Value));
                    break;

                case PartyAction.MessageTypeFormAcknowledge:
                    await ExecutePartyAction(request.PartyAction, () => _charactersRepository.AcknowledgePartyFormCancellation(
                        ValidateCustomerGuid(request), request.PartyMembers[0].CharName, actorRegistration.Value, mutationId.Value));
                    break;

                case PartyAction.MessageTypeKick:
                case PartyAction.MessageTypeLeave:
                case PartyAction.MessageTypeDismiss:
                    await ExecutePartyAction(request.PartyAction, () => HandleRemoveOrDismiss(request));
                    break;

                case PartyAction.MessageTypeMakeLead:
                    await ExecutePartyAction(request.PartyAction, () => HandleMakeLeader(request));
                    break;

                case PartyAction.MessageTypeUpdateInfo:
                    await ExecutePartyAction(request.PartyAction, () => HandleUpdateInfo(request));
                    break;

                case PartyAction.MessageTypeMemberStatus:
                    await ExecutePartyAction(request.PartyAction, () => HandleMemberStatus(request, actorRegistration));
                    break;

                case PartyAction.MessageTypeRaid:
                case PartyAction.MessageTypeLoot:
                    _logger.LogWarning("Party action {PartyAction} is not implemented.", request.PartyAction);
                    ThrowInvalidArgument($"{request.PartyAction} is not implemented.");
                    break;

                default:
                    _logger.LogWarning("Unsupported party action {PartyAction}.", request.PartyAction);
                    ThrowInvalidArgument($"Unsupported party action: {request.PartyAction}.");
                    break;
            }

            return new Empty();
        }

        private async Task HandleAsk(PartyToSend request)
        {
            ValidateAsk(request);

            PartyMemberInfo target = request.PartyMembers[1];
            if (!_partyClients.TryGetValue(target.CharName, out ClientInfo client) || client == null)
            {
                _logger.LogWarning("Party ask for {TargetCharName} dropped: the target has no registered party stream.", target.CharName);
                return;
            }

            try
            {
                await client.WriteAsync(request);
            }
            catch (OperationCanceledException) when (client.RegistrationEnded.IsCancellationRequested)
            {
                // The target's stream ended before the write; same outcome as finding none registered.
                _logger.LogWarning("Party ask for {TargetCharName} dropped: the target's party stream ended.", target.CharName);
            }
        }

        private async Task HandleCreateOrAdd(PartyToSend request, Guid? mutationId, Guid? actorRegistration,
            Guid? inviteeRegistration, bool requiresFormIntent)
        {
            Guid customerGuid = ValidateCustomerGuid(request);

            if (request.PartyAction == PartyAction.MessageTypeCreate)
            {
                ValidateCreate(request);
            }
            else
            {
                ValidateAdd(request);
            }

            _customerGuid.CustomerGUID = customerGuid;
            CreatePartyOrAddMemberRequest createPartyOrAddMemberRequest = new CreatePartyOrAddMemberRequest();
            createPartyOrAddMemberRequest.SetData(_charactersRepository, _customerGuid, request);

            PartyToSend partyInformation = await createPartyOrAddMemberRequest.Handle(mutationId, actorRegistration, inviteeRegistration, requiresFormIntent);
            if (partyInformation != null)
            {
                await BroadcastToMembers(partyInformation.PartyMembers, partyInformation);
            }
        }

        private async Task HandleRemoveOrDismiss(PartyToSend request)
        {
            Guid customerGuid = ValidateCustomerGuid(request);

            switch (request.PartyAction)
            {
                case PartyAction.MessageTypeKick:
                    ValidateKick(request);
                    break;
                case PartyAction.MessageTypeLeave:
                    ValidateLeave(request);
                    break;
                case PartyAction.MessageTypeDismiss:
                    ValidateDismiss(request);
                    break;
            }

            _customerGuid.CustomerGUID = customerGuid;
            LeavePartyRequest leavePartyRequest = new LeavePartyRequest();
            leavePartyRequest.SetData(_charactersRepository, _customerGuid, request);

            PartyToSend party = await leavePartyRequest.Handle();
            PartyToSend removedParty = new PartyToSend
            {
                PartyAction = request.PartyAction
            };

            IEnumerable<PartyMemberInfo> removedPartyMembers = request.PartyAction switch
            {
                PartyAction.MessageTypeDismiss => party.PartyMembers,
                PartyAction.MessageTypeKick => request.PartyMembers.Where(partyMember => !partyMember.PartyLeader),
                _ => request.PartyMembers
            };

            // Removed members go first and the authoritative roster last: the database resolves a kick target
            // by GUID or name, so a request's target name can still be a survivor, and a stream without
            // snapshot support forwards both messages as sent. Each delivery is bounded and
            // BroadcastPartyUpdate logs failures so a stalled stream cannot block the survivors.
            await BroadcastToMembers(removedPartyMembers, removedParty);

            if (request.PartyAction == PartyAction.MessageTypeDismiss)
            {
                return;
            }

            await BroadcastToMembers(party.PartyMembers, party);
        }

        // Only party_info.party_name is applied. Description, exp and loot distribution reach the same
        // party through their own validated PUT endpoints and stay authoritative there, so a rename
        // cannot clobber a concurrent change to one of them.
        private async Task HandleUpdateInfo(PartyToSend request)
        {
            Guid customerGuid = ValidateCustomerGuid(request);
            ValidateUpdateInfo(request);

            _customerGuid.CustomerGUID = customerGuid;
            PartyMemberInfo leader = GetLeader(request);

            PartyToSend party = await _charactersRepository.UpdatePartyName(
                customerGuid,
                Guid.Parse(request.PartyInfo.PartyGuid),
                leader.CharName,
                leader.CharGuid,
                request.PartyInfo.PartyName);

            await BroadcastToMembers(party.PartyMembers, party);
        }

        private async Task HandleMakeLeader(PartyToSend request)
        {
            Guid customerGuid = ValidateCustomerGuid(request);
            ValidateMakeLeader(request);

            _customerGuid.CustomerGUID = customerGuid;
            ChangePartyLeaderRequest changePartyLeaderRequest = new ChangePartyLeaderRequest();
            changePartyLeaderRequest.SetData(_charactersRepository, _customerGuid, request);

            PartyToSend partyLeaderChanged = await changePartyLeaderRequest.Handle();
            await BroadcastToMembers(partyLeaderChanged.PartyMembers, partyLeaderChanged);
        }

        // Relayed from the sender's last delivered roster, with no database read: a sender whose stream does not
        // hold this party is dropped, and a member without a stream simply misses the update. A report from a
        // registration the sender has replaced (the zone it left) is dropped, so it cannot follow the new zone's.
        private async Task HandleMemberStatus(PartyToSend request, Guid? senderRegistration)
        {
            ValidateMemberStatus(request);
            if (!senderRegistration.HasValue)
            {
                ThrowInvalidArgument($"Member status requires the sender's {RegistrationHeader}.");
            }
            PartyMemberInfo sender = request.PartyMembers[0];
            Guid partyGuid = Guid.Parse(request.PartyInfo.PartyGuid);

            if (!_partyClients.TryGetValue(sender.CharName, out ClientInfo senderClient) || senderClient == null
                || senderClient.Registration != senderRegistration)
            {
                return;
            }

            PartyToSend roster = senderClient.Roster;
            if (roster?.PartyInfo == null || !Guid.TryParse(roster.PartyInfo.PartyGuid, out Guid rosterGuid) || rosterGuid != partyGuid
                || !roster.PartyMembers.Any(member => string.Equals(member.CharName, sender.CharName, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            PartyToSend relay = new PartyToSend
            {
                CustomerGuid = request.CustomerGuid,
                PartyAction = PartyAction.MessageTypeMemberStatus,
                PartyInfo = new PartyInfo { PartyGuid = roster.PartyInfo.PartyGuid }
            };
            relay.PartyMembers.Add(new PartyMemberInfo { CharName = senderClient.UserName, Status = sender.Status });

            List<Task> writes = new List<Task>();
            foreach (PartyMemberInfo member in roster.PartyMembers)
            {
                if (string.Equals(member.CharName, sender.CharName, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(member.CharName)
                    || !_partyClients.TryGetValue(member.CharName, out ClientInfo client) || client == null)
                {
                    continue;
                }

                writes.Add(WriteMemberStatus(client, relay));
            }

            await Task.WhenAll(writes);
        }

        private async Task WriteMemberStatus(ClientInfo client, PartyToSend relay)
        {
            try
            {
                await client.WriteAsync(relay);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Party member status not delivered to {CharName}.", client.UserName);
            }
        }

        private async Task ExecutePartyAction(PartyAction partyAction, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (RpcException ex)
            {
                _logger.LogWarning("Party action {PartyAction} rejected: {StatusCode} {Detail}", partyAction, ex.StatusCode, ex.Status.Detail);
                throw;
            }
            catch (Exception ex) when (IsValidationException(ex))
            {
                string reason = GetClientSafeValidationMessage(ex);
                _logger.LogWarning(ex, "Party action {PartyAction} rejected: {Reason}", partyAction, reason);
                throw new RpcException(new Status(StatusCode.InvalidArgument, reason));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Party action {PartyAction} failed.", partyAction);
                throw new RpcException(new Status(StatusCode.Internal, "Party action failed."));
            }
        }

        private async Task BroadcastToMembers(IEnumerable<PartyMemberInfo> partyMembers, PartyToSend message)
        {
            await BroadcastPartyUpdate(partyMembers, message, _logger);
        }

        // A member with no registered RegisterParty stream is skipped, and the caller still sees the
        // action succeed — the roster simply never reaches them. Log it: silence here is the reason a
        // working party action looks like nothing happened. A write that fails (a stream closing
        // mid-write, or the roster re-read throwing) is logged the same way and does not fail the
        // broadcast: the party change is already committed, and one dead stream must not stop the
        // caller's other broadcasts or turn the action into an error.
        public static async Task BroadcastPartyUpdate(IEnumerable<PartyMemberInfo> partyMembers, PartyToSend message, ILogger logger = null)
        {
            List<Task> partyTasks = new List<Task>();
            List<string> unreachableMembers = new List<string>();

            foreach (PartyMemberInfo partyMember in partyMembers)
            {
                if (string.IsNullOrWhiteSpace(partyMember.CharName))
                {
                    continue;
                }

                if (!_partyClients.TryGetValue(partyMember.CharName, out ClientInfo client) || client == null)
                {
                    unreachableMembers.Add(partyMember.CharName);
                    continue;
                }

                partyTasks.Add(WritePartyUpdate(client, partyMember.CharName, message, logger));
            }

            if (unreachableMembers.Count > 0)
            {
                logger?.LogWarning(
                    "Party {PartyAction} update not delivered to {UnreachableCount} of {MemberCount} member(s) with no registered party stream: {Members}.",
                    message.PartyAction,
                    unreachableMembers.Count,
                    unreachableMembers.Count + partyTasks.Count,
                    string.Join(", ", unreachableMembers));
            }

            await Task.WhenAll(partyTasks);
        }

        private static async Task WritePartyUpdate(ClientInfo client, string charName, PartyToSend message, ILogger logger)
        {
            try
            {
                await client.WriteAsync(message, rosterUpdate: true);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Party {PartyAction} update not delivered to {CharName}: the party stream write failed.",
                    message.PartyAction, charName);
            }
        }

        private static Guid ValidateCustomerGuid(PartyToSend request)
        {
            if (!Guid.TryParse(request.CustomerGuid, out Guid customerGuid) || customerGuid == Guid.Empty)
            {
                ThrowInvalidArgument("A valid customer_guid is required.");
            }

            return customerGuid;
        }

        private static void ValidatePartyGuid(PartyToSend request)
        {
            if (request.PartyInfo == null || !Guid.TryParse(request.PartyInfo.PartyGuid, out Guid partyGuid) || partyGuid == Guid.Empty)
            {
                ThrowInvalidArgument("A valid party_info.party_guid is required.");
            }
        }

        private static void ValidateAsk(PartyToSend request)
        {
            if (request.PartyMembers.Count < 2)
            {
                ThrowInvalidArgument("Ask requires requester and target party members.");
            }

            RequireMemberName(request.PartyMembers[0], "requester");
            RequireMemberName(request.PartyMembers[1], "target");
        }

        private static void ValidateCreate(PartyToSend request)
        {
            ValidateCustomerGuid(request);

            PartyMemberInfo leader = GetLeader(request);
            if (leader == null)
            {
                ThrowInvalidArgument("Create requires a party member with party_leader set to true.");
            }

            RequireMemberName(leader, "leader");
            RequireDistinctMemberNames(request.PartyMembers);
        }

        private static void ValidateAdd(PartyToSend request)
        {
            ValidateCustomerGuid(request);
            ValidatePartyGuid(request);

            PartyMemberInfo leader = GetLeader(request);
            if (leader == null)
            {
                ThrowInvalidArgument("Add requires the acting leader with party_leader set to true.");
            }

            RequireMemberName(leader, "leader");

            List<PartyMemberInfo> targets = GetNonLeaderMembers(request).ToList();
            if (!targets.Any())
            {
                ThrowInvalidArgument("Add requires at least one target member.");
            }

            foreach (PartyMemberInfo target in targets)
            {
                RequireMemberName(target, "target");
                RequireDifferentCharacters(leader, target, "Leader cannot add themself.");
            }

            RequireDistinctMemberNames(request.PartyMembers);
        }

        private static void ValidateKick(PartyToSend request)
        {
            ValidateCustomerGuid(request);
            ValidatePartyGuid(request);

            PartyMemberInfo leader = GetLeader(request);
            if (leader == null)
            {
                ThrowInvalidArgument("Kick requires the acting leader with party_leader set to true.");
            }

            RequireMemberName(leader, "leader");

            List<PartyMemberInfo> targets = GetNonLeaderMembers(request).ToList();
            if (!targets.Any())
            {
                ThrowInvalidArgument("Kick requires at least one target member.");
            }

            foreach (PartyMemberInfo target in targets)
            {
                RequireMemberName(target, "target");
                RequireDifferentCharacters(leader, target, "Leader cannot kick themself.");
            }

            RequireDistinctMemberNames(request.PartyMembers);
        }

        private static void ValidateLeave(PartyToSend request)
        {
            ValidateCustomerGuid(request);
            ValidatePartyGuid(request);

            if (request.PartyMembers.Count != 1)
            {
                ThrowInvalidArgument("Leave requires exactly the leaving member.");
            }

            RequireMemberName(request.PartyMembers[0], "member");
        }

        private static void ValidateDismiss(PartyToSend request)
        {
            ValidateCustomerGuid(request);
            ValidatePartyGuid(request);

            PartyMemberInfo leader = GetLeader(request);
            if (leader == null)
            {
                ThrowInvalidArgument("Dismiss requires the acting leader with party_leader set to true.");
            }

            RequireMemberName(leader, "leader");
        }

        private static void ValidateMakeLeader(PartyToSend request)
        {
            ValidateCustomerGuid(request);
            ValidatePartyGuid(request);

            PartyMemberInfo leader = GetLeader(request);
            if (leader == null)
            {
                ThrowInvalidArgument("Make leader requires the current leader with party_leader set to true.");
            }

            RequireMemberName(leader, "leader");

            List<PartyMemberInfo> targets = GetNonLeaderMembers(request).ToList();
            if (targets.Count != 1)
            {
                ThrowInvalidArgument("Make leader requires exactly one target member.");
            }

            PartyMemberInfo target = targets[0];
            RequireMemberName(target, "target");
            RequireDifferentCharacters(leader, target, "Leader cannot grant leader to themself.");
            RequireDistinctMemberNames(request.PartyMembers);
        }

        private static void ValidateUpdateInfo(PartyToSend request)
        {
            ValidateCustomerGuid(request);
            ValidatePartyGuid(request);

            PartyMemberInfo leader = GetLeader(request);
            if (leader == null)
            {
                ThrowInvalidArgument("Update info requires the acting leader with party_leader set to true.");
            }

            RequireMemberName(leader, "leader");

            if (string.IsNullOrWhiteSpace(request.PartyInfo?.PartyName))
            {
                ThrowInvalidArgument("A party_info.party_name is required.");
            }
        }

        private static void ValidateMemberStatus(PartyToSend request)
        {
            ValidateCustomerGuid(request);
            ValidatePartyGuid(request);

            if (request.PartyMembers.Count != 1 || request.PartyMembers[0].Status == null)
            {
                ThrowInvalidArgument("Member status requires exactly the sending member and its status.");
            }

            RequireMemberName(request.PartyMembers[0], "member");
        }

        // The character performing the action: the requester for Ask, the leaving member for Leave, the
        // reporting member for a status, and the leader for every leader action (matching who the handlers
        // and repository act as).
        private static PartyMemberInfo GetActingCharacter(PartyToSend request)
        {
            return request.PartyAction switch
            {
                PartyAction.MessageTypeAsk or PartyAction.MessageTypeLeave or PartyAction.MessageTypeMemberStatus => request.PartyMembers.FirstOrDefault(),
                _ => GetLeader(request)
            };
        }

        private static PartyMemberInfo GetLeader(PartyToSend request)
        {
            return request.PartyMembers.FirstOrDefault(partyMember => partyMember.PartyLeader);
        }

        private static IEnumerable<PartyMemberInfo> GetNonLeaderMembers(PartyToSend request)
        {
            return request.PartyMembers.Where(partyMember => !partyMember.PartyLeader);
        }

        private static void RequireMemberName(PartyMemberInfo member, string role)
        {
            if (member == null || string.IsNullOrWhiteSpace(member.CharName))
            {
                ThrowInvalidArgument($"A valid {role} char_name is required.");
            }
        }

        private static void RequireDifferentCharacters(PartyMemberInfo actor, PartyMemberInfo target, string message)
        {
            if (string.Equals(actor.CharName, target.CharName, StringComparison.OrdinalIgnoreCase))
            {
                ThrowInvalidArgument(message);
            }
        }

        private static void RequireDistinctMemberNames(IEnumerable<PartyMemberInfo> partyMembers)
        {
            bool hasDuplicate = partyMembers
                .Where(partyMember => !string.IsNullOrWhiteSpace(partyMember.CharName))
                .GroupBy(partyMember => partyMember.CharName, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() > 1);

            if (hasDuplicate)
            {
                ThrowInvalidArgument("Party member char_name values must be unique within the request.");
            }
        }

        private static bool IsValidationException(Exception ex)
        {
            if (ex is ArgumentException || ex is InvalidOperationException)
            {
                return true;
            }

            string exceptionName = ex.GetType().FullName;
            if (!string.Equals(exceptionName, "Npgsql.PostgresException", StringComparison.Ordinal))
            {
                return false;
            }

            string sqlState = ex.GetType().GetProperty("SqlState")?.GetValue(ex)?.ToString();
            return sqlState == "P0001" || sqlState == "23505";
        }

        private static string GetClientSafeValidationMessage(Exception ex)
        {
            string message = ex.Message;
            int detailStart = message.IndexOf("DETAIL:", StringComparison.OrdinalIgnoreCase);
            if (detailStart > 0)
            {
                message = message.Substring(0, detailStart).Trim();
            }

            return string.IsNullOrWhiteSpace(message) ? "Invalid party request." : message;
        }

        private static void ThrowInvalidArgument(string message)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, message));
        }
    }

    public class ClientInfo
    {
        public long RegistrationOrder { get; init; }
        public Guid? Registration { get; init; }
        public string Id { get; set; }
        public string UserName { get; set; }
        public IServerStreamWriter<PartyToSend> ServerStreamWriter { get; set; }
        public Func<CancellationToken, Task<PartyToSend>> ReadCurrentRoster { get; init; }
        private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(5);
        private readonly CancellationTokenSource _registrationEnded = new();
        internal CancellationToken RegistrationEnded => _registrationEnded.Token;
        internal void EndRegistration() => _registrationEnded.Cancel();

        // The roster this stream last received; member status relays go to these members only.
        public PartyToSend Roster => RegistrationEnded.IsCancellationRequested ? null : _roster;

        private volatile PartyToSend _roster;
        private readonly SemaphoreSlim _writer = new SemaphoreSlim(0, 1);
        private readonly object _snapshotLock = new object();
        private bool _snapshotDirty;
        private bool _snapshotFinished;
        private int _snapshotWriterReleased;

        public bool TryFinishSnapshot()
        {
            lock (_snapshotLock)
            {
                if (_snapshotDirty)
                {
                    _snapshotDirty = false;
                    return false;
                }
                _snapshotFinished = true;
                return true;
            }
        }

        public void SetRoster(PartyToSend roster)
        {
            _roster = roster?.PartyInfo != null && roster.PartyMembers.Count > 0 ? roster : null;
        }

        public void ReleaseSnapshotWriter()
        {
            if (Interlocked.Exchange(ref _snapshotWriterReleased, 1) == 0)
            {
                _writer.Release();
            }
        }

        // Keep the writer across retries so a later broadcast cannot overtake this refresh.
        private async Task<PartyToSend> ReadRosterWithRetry(CancellationToken cancellation)
        {
            const int maxAttempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    return await ReadCurrentRoster(cancellation);
                }
                catch (Exception) when (attempt < maxAttempts && !cancellation.IsCancellationRequested)
                {
                    await Task.Delay(50 * attempt, cancellation);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    // The registration or the delivery budget ended the read; WriteAsync handles both.
                    throw;
                }
                catch
                {
                    // Stop relaying from the stale roster and end this stream so the client re-registers.
                    EndRegistration();
                    throw;
                }
            }
        }

        public async Task WriteAsync(PartyToSend message, bool rosterUpdate = false)
        {
            lock (_snapshotLock)
            {
                if (rosterUpdate && !_snapshotFinished)
                {
                    _snapshotDirty = true;
                    return;
                }
            }

            // One deadline includes queueing, roster retries and the transport write. The write API cannot be
            // cancelled and a cancelled read can be slow to exit, so bound the caller's wait independently.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(RegistrationEnded);
            budget.CancelAfter(DeliveryTimeout);
            Task delivery = DeliverAsync(message, rosterUpdate, budget.Token);
            try
            {
                await delivery.WaitAsync(budget.Token);
            }
            catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
            {
                _ = ObserveCompletionAsync(delivery);
                if (RegistrationEnded.IsCancellationRequested)
                {
                    throw;
                }

                EndRegistration();
                throw new TimeoutException($"Party stream delivery exceeded {DeliveryTimeout}.", ex);
            }
        }

        private static async Task ObserveCompletionAsync(Task delivery)
        {
            // The transport may fault later as gRPC tears down the expired registration.
            await delivery.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        private async Task DeliverAsync(PartyToSend message, bool rosterUpdate, CancellationToken cancellation)
        {
            await _writer.WaitAsync(cancellation);
            try
            {
                // Party writes commit in database order, but their broadcasts can arrive out of order.
                if (rosterUpdate && ReadCurrentRoster != null)
                {
                    PartyToSend current = await ReadRosterWithRetry(cancellation);
                    if (current == null || current.PartyMembers.Count == 0)
                    {
                        message = new PartyToSend { CustomerGuid = message.CustomerGuid, PartyAction = PartyAction.MessageTypeLeave };
                    }
                    else
                    {
                        if (current.PartyInfo.PartyGuid != message.PartyInfo?.PartyGuid)
                        {
                            return;
                        }

                        current.PartyAction = message.PartyAction == PartyAction.MessageTypeCreate
                            ? PartyAction.MessageTypeCreate
                            : PartyAction.MessageTypeAdd;
                        message = current;
                    }
                }

                cancellation.ThrowIfCancellationRequested();
                await ServerStreamWriter.WriteAsync(message);
                cancellation.ThrowIfCancellationRequested();
                if (rosterUpdate && ReadCurrentRoster != null)
                {
                    SetRoster(message.PartyAction == PartyAction.MessageTypeLeave ? null : message);
                }
            }
            finally
            {
                // Only the actual delivery releases the writer, even if its caller timed out.
                _writer.Release();
            }
        }
    }
}
