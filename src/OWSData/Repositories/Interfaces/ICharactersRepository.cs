using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GuildServiceApp.Protos;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Models.Tables;
using PartyServiceApp.Protos;

namespace OWSData.Repositories.Interfaces
{
    public interface ICharactersRepository
    {
        Task AddCharacterToMapInstanceByCharName(Guid customerGUID, string characterName, int mapInstanceID);
        Task ReleaseCharacterMapReservation(Guid customerGUID, string characterName, int mapInstanceID);
        // For a spin-up whose command never reached a launcher: deletes the zone instance row and every reservation on
        // it, but only while the row is still waiting for its server (Status 1). Returns whether the row was deleted.
        // Without this the row stays for up to two minutes and each joiner who finds it waits on it instead of spinning
        // up a new instance.
        Task<bool> RemoveUnstartedMapInstance(Guid customerGUID, int mapInstanceID);
        // For a write the caller has already tied to the player's own session (the public API). A zone save uses
        // AddOrUpdateOwnedCustomCharacterData.
        Task AddOrUpdateCustomCharacterData(Guid customerGUID, AddOrUpdateCustomCharacterData addOrUpdateCustomCharacterData);
        // The standalone zone saves below return null when written, else why not: "character_not_found", "stale_owner"
        // (Postgres: the character has an owner and ownerToken is neither that owner nor the one a running handover
        // replaced) or, where a zone instance is passed, "stale_zone".
        Task<string> AddOrUpdateOwnedCustomCharacterData(Guid customerGUID, AddOrUpdateCustomCharacterData addOrUpdateCustomCharacterData, Guid? ownerToken);
        Task<MapInstances> CheckMapInstanceStatus(Guid customerGUID, int mapInstanceID);
        Task CleanUpInstances(Guid customerGUID);
        Task<CharacterSaveData> GetSaveDataByCharName(Guid customerGUID, string characterName);
        Task<IEnumerable<CustomCharacterData>> GetCustomCharacterData(Guid customerGUID, string characterName);
        Task<IEnumerable<GetCharStatsByCharName>> GetCharStatsByCharName(Guid customerGUID, string characterName);
        Task<IEnumerable<GetCharQuestsByCharName>> GetCharQuetsByCharName(Guid customerGUID, string characterName);
        Task<IEnumerable<GetCharInventoryByCharName>> GetCharInventoryByCharName(Guid customerGUID, string characterName);
        Task<GetCharByCharName> GetCharByCharName(Guid customerGUID, string characterName);
        Task<JoinMapByCharName> JoinMapByCharName(Guid customerGUID, string characterName, string zoneName, int playerGroupType);
        // callerZoneInstanceId is the MapInstanceID of the zone server issuing the save. When supplied,
        // the write is refused if the character has since been handed to a different instance. Returns
        // false when refused. Null keeps the legacy last-write-wins behaviour.
        // saveOrder orders the stat, quest and ability saves of one owner token (issue #247): each key keeps the version
        // of the save that last wrote it, and an older save from the same token leaves that key alone, so a save that
        // reached the character row lock late cannot put back older values. Keys a save does not carry are kept.
        // "Older" depends on the save mode the token was claimed with (ICharacterOwnersRepository.ClaimByName
        // sequencedSaves), kept for the token's life: a sequenced token's saves are ordered by SaveOrder.Sequence (an
        // equal one is the same save sent again and writes nothing new), and one without a Sequence is refused
        // with "save_sequence_required" and writes nothing; any other token's saves are ordered by SaveOrder.ReceivedAt, when CharacterPersistence received the request,
        // and a Sequence is ignored. Null stamps the save at the call. The current owner's saves win over a replaced
        // owner's, whatever the order. A null ownerToken (only possible while the character has no owner) stays
        // last-write-wins (Postgres).
        Task<string> UpdateCharacterStats(Guid customerGUID, string characterName, IEnumerable<UpdateCharacterStats> updateCharacterStats, Guid? ownerToken,
            int? callerZoneInstanceId = null, SaveOrder saveOrder = null);
        Task<string> UpdateCharacterQuests(Guid customerGUID, string characterName, IEnumerable<UpdateCharacterQuest> updateCharacterQuests, Guid? ownerToken,
            int? callerZoneInstanceId = null, SaveOrder saveOrder = null);
        // Whole-bag rewrite. expectedRevision is opt-in: pass the Characters.EconomyRevision the bag
        // was computed from to have a stale snapshot rejected instead of clobbering a shop
        // transaction that committed in the meantime; pass null for legacy last-write-wins.
        // ownerToken is the caller's CharacterOwners token. Once the character has an owner, a save whose token is
        // neither that owner nor the one a running handover replaced is refused with "stale_owner" and writes nothing.
        // It is checked under the Characters row lock, so a claim cannot commit between the check and the write.
        // A null token passes only while the character has no owner (legacy builds).
        // saveSeq is opt-in and orders one owner's bag saves: a number that grows with every bag save sent with the
        // same ownerToken. Under the row lock, a saveSeq not above the one last stored by that ownerToken
        // (Characters.InventorySaveSeq / InventorySaveSeqOwner) writes nothing and returns Success with "superseded";
        // otherwise the bag is written and the saveSeq stored with its owner. Different owners are not compared by
        // saveSeq: a new owner's first numbered save is written whatever its value, and after it a late save from the
        // owner it replaced is "superseded". Null keeps last-write-wins between saves, and neither reads nor changes
        // the stored order.
        Task<UpdateCharacterInventoryResponse> UpdateCharacterInventory(Guid customerGUID, string characterName, IEnumerable<UpdateCharacterInventory> updateCharacterInventory, Guid? ownerToken, long? expectedRevision = null, long? saveSeq = null);
        // Quests, inventory and stats in one transaction. Every section is required (an empty list is a
        // valid empty section, null is rejected) because the inventory write replaces the whole bag.
        // ownerToken works as in UpdateCharacterInventory; a stale owner writes nothing.
        // callerZoneInstanceId works as in UpdateCharacterStats; a stale zone writes nothing.
        // expectedRevision works as in UpdateCharacterInventory, and requireExpectedRevision refuses a
        // revision-less bag with "revision_required". Either revision refusal skips only the bag: quests
        // and stats still commit (together), and the response reports the refusal with Success = false.
        // saveSeq orders the bag as in UpdateCharacterInventory: a superseded bag is skipped and the response
        // reports "superseded" with Success = true. It orders the quests and stats separately, against
        // Characters.ProgressSaveSeq / ProgressSaveSeqOwner with the same owner rules. When the same ownerToken already
        // wrote them with a higher saveSeq, this older save still writes the quests and stats no newer save wrote: ones
        // with no row, and ones last written with a lower saveSeq. It leaves alone the rest, a standalone save's and
        // rows without a version included. They are skipped together only for a save without a token, and for a
        // replaced owner's once the new owner has written them. Otherwise (the same saveSeq again included) they are
        // written and the saveSeq stored with its owner. A bag-only save never moves that order, so
        // a combined save it superseded still writes its quests and stats. Neither does a reward claim, but the quest
        // rows it wrote keep its saveSeq (CharQuests.ClaimSaveSeq / ClaimSaveSeqOwner), and a combined save that claim
        // outranks skips those rows only (not for a token with sequencedSaves, whose quests follow SaveSequence alone).
        // saveOrder orders the quests and stats per key as in UpdateCharacterStats: a save leaves alone a key that a newer
        // save (a standalone one, say) already wrote, and so does the same save sent again. A token without
        // sequencedSaves orders its combined saves and reward claims among themselves by saveSeq, not by receipt. A token
        // with sequencedSaves orders its quests and stats by SaveSequence alone, never by ProgressSaveSeq.
        // saveOrder does not affect the bag. A "save_sequence_required" refusal writes none of the three sections and
        // stores neither order.
        Task<UpdateCharacterDataResponse> UpdateCharacterData(Guid customerGUID, string characterName, IEnumerable<UpdateCharacterQuest> updateCharacterQuests,
            IEnumerable<UpdateCharacterInventory> updateCharacterInventory, IEnumerable<UpdateCharacterStats> updateCharacterStats, Guid? ownerToken,
            int? callerZoneInstanceId = null, long? expectedRevision = null, bool requireExpectedRevision = false, long? saveSeq = null, SaveOrder saveOrder = null);
        // A dialogue reward claim: the whole bag, quest rows and one custom data field in one transaction, all or
        // nothing. expectedRevision is required and every bag refusal (revision_required, superseded, stale_revision)
        // refuses the whole claim. For a token without sequencedSaves it is also "superseded" when a newer combined save
        // already wrote its quests and stats; a token with sequencedSaves orders the quest rows by SaveSequence only.
        // operationId makes a retry safe: a committed claim replays its stored result.
        // saveOrder orders the quest rows as in UpdateCharacterQuests; "save_sequence_required" refuses the whole claim,
        // and so does "quest_superseded" when a newer save of the token already wrote one of the claim's quest rows. That
        // refusal is recorded under operationId and replayed to a retry, which would otherwise be received after the save
        // that refused it and win; the other refusals record nothing.
        Task<UpdateCharacterDataResponse> CommitRewardClaim(Guid customerGUID, string characterName, Guid operationId,
            IEnumerable<UpdateCharacterInventory> updateCharacterInventory, IEnumerable<UpdateCharacterQuest> updateCharacterQuests,
            string customFieldName, string fieldValue, Guid? ownerToken, long? expectedRevision, long? saveSeq, SaveOrder saveOrder = null);
        // Absolute wallet write. expectedRevision is opt-in, mirroring UpdateCharacterInventory: pass the
        // Characters.EconomyRevision the wallet was computed from to have a stale copy rejected instead of
        // undoing a shop transaction that committed in the meantime; pass null for legacy last-write-wins.
        // Response carries the post-write EconomyRevision (0 when unsupported) so callers can resync.
        // Postgres refuses the write with ReasonCode "stale_owner" when the character has an owner and ownerToken is
        // neither that owner nor the one a running handover replaced.
        Task<UpdateCharacterCurrencyResponse> UpdateCharacterCurrency(Guid customerGUID, string characterName, int gold, Guid? ownerToken, long? expectedRevision = null);
        Task<string> UpdateCharacterClass(Guid customerGUID, string characterName, string className, Guid? ownerToken);
        /// <summary>Upserts the abilities in <paramref name="characterAbilities"/> (a camelCase JSON array).</summary>
        Task<string> UpdateCharacterAbilities(Guid customerGUID, string characterName, string characterAbilities, Guid? ownerToken, SaveOrder saveOrder = null);
        // False when nothing was written: the character is unknown, or (Postgres) it has an owner and ownerToken is
        // neither that owner nor the one a running handover replaced. The ownership check is part of the write.
        Task<bool> UpdatePosition(Guid customerGUID, string characterName, string mapName, float X, float Y, float Z, float RX, float RY, float RZ, Guid? ownerToken = null);
        Task<bool> PlayerLogout(Guid customerGUID, string characterName, Guid? ownerToken = null);
        Task<MapInstances> SpinUpInstance(Guid customerGUID, string zoneName, int playerGroupId = 0);
        Task AddQuestListToDatabase(Guid customerGUID, IEnumerable<AddQuestListToDabase> addQuestListToDabase);
        Task<IEnumerable<GetQuestsFromDb>> GetQuestsFromDatabase(Guid customerGUID);

        Task<PartyToSend> CreatePartyOrAddMember(Guid customerGUID, PartyToSend partyRequest, Guid? mutationId = null, Guid? actorRegistration = null, Guid? inviteeRegistration = null, bool requiresFormIntent = false);
        Task<long> RegisterPartyMutationParticipant(Guid customerGUID, string characterName, Guid registrationId, CancellationToken cancellationToken);
        Task PreparePartyFormCreate(Guid customerGUID, string characterName, Guid registrationId, Guid mutationId);
        Task<IEnumerable<Guid>> GetCanceledPartyFormCreates(Guid customerGUID, string characterName, Guid registrationId);
        Task AcknowledgePartyFormCancellation(Guid customerGUID, string characterName, Guid registrationId, Guid mutationId);
        Task<bool> ResolvePartyMutation(Guid customerGUID, Guid mutationId, string characterName);
        Task<PartyToSend> GetInitialPartySettings(Guid customerGUID, string charName);

        Task<PartyToSend> LeaveParty(Guid customerGUID, PartyToSend partyRequest);

        Task<PartyToSend> ChangePartyLeader(Guid customerGUID, PartyToSend partyRequest);
        Task<bool> IsPartyNameAvailable(Guid customerGUID, string partyName);
        Task<string> GenerateAvailablePartyName(Guid customerGUID);
        Task<PartyToSend> UpdatePartyName(Guid customerGUID, Guid partyGuid, string actorCharName, string actorCharGuid, string partyName);
        Task<PartyToSend> UpdatePartyDescription(Guid customerGUID, Guid partyGuid, string actorCharName, string actorCharGuid, string partyDescription);
        Task<PartyToSend> UpdatePartyExpDistribution(Guid customerGUID, Guid partyGuid, string actorCharName, string actorCharGuid, int expDistributionMode);
        Task<PartyToSend> UpdatePartyLootDistribution(Guid customerGUID, Guid partyGuid, string actorCharName, string actorCharGuid, int lootDistributionMode);

        Task<GuildToSend> CreateGuildOrAddMember(Guid customerGUID, GuildToSend guildRequest);

        Task<GuildToSend> GetInitialGuildSettings(Guid customerGUID, string charName);

        Task<GuildToSend> AddGuildAbilities(Guid customerGUID, GuildToSend guildInfo);
        Task<IEnumerable<CharacterAbilityDto>> GetCharacterAbilities(Guid customerGUID, string characterName);

        // Management-console character administration. These are cross-user lookups and
        // writes with no session check of their own, so they must only be reached from
        // OWSManagement, never from the public API.
        Task<IEnumerable<AdminCharacterSummary>> GetCharactersForUser(Guid customerGUID, Guid userGUID);
        Task<IEnumerable<AdminCharacterSummary>> SearchCharacters(Guid customerGUID, string searchText);
        // Null leaves a flag unchanged, so a caller can toggle one without knowing the others.
        Task<SuccessAndErrorMessage> SetCharacterFlags(Guid customerGUID, int characterID, bool? isAdmin, bool? isModerator, bool? isInternalNetworkTestUser);
    }
}
