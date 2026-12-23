using Microsoft.AspNetCore.Mvc;
using OWSCharacterPersistence.Services;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Interfaces;
using OWSShared.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace OWSCharacterPersistence.Requests.Characters
{
    public class UpdateCharacterDataRequest : IOwnedCharacterWrite
    {
        public string CharacterName { get; set; }
        public Guid? OwnerToken { get; set; }
        string IOwnedCharacterWrite.OwnedCharacterName => CharacterName;
       
        public IEnumerable<UpdateCharacterQuest> CharQuests { get; set; }

        public IEnumerable<UpdateCharacterInventory> CharInventory { get; set; }

        public IEnumerable<UpdateCharacterStats> CharStats { get; set; }

        // The Characters.EconomyRevision CharInventory was computed from; same contract as
        // UpdateCharacterInventoryRequest.ExpectedRevision. This is the periodic autosave, so it is the
        // write most likely to land a stale bag over a shop transaction that just committed.
        public long? ExpectedRevision { get; set; }

        // Order of this caller's saves; same contract and same counter as UpdateCharacterInventoryRequest.SaveSeq.
        // The bag and the quests and stats are ordered separately: a superseded bag skips CharInventory and the
        // reply is Success with ReasonCode "superseded"; CharQuests and CharStats are skipped only when a newer
        // save of them through this request is stored (this owner's with a higher SaveSeq, or the owner's that
        // replaced this one), so a newer bag-only save does not hold them back. A newer CommitRewardClaim holds back
        // only the quests it wrote.
        public long? SaveSeq { get; set; }

        // MapInstanceID of the zone server sending this save. The backend refuses the write if the
        // character has since been handed to a different instance. Omit for legacy callers.
        public int? ZoneInstanceID { get; set; }

        private Guid customerGUID;
        private ICharactersRepository charactersRepository;
        private EconomyOptions economyOptions;
        private RevisionlessSaveMonitor revisionlessSaves;

        public void SetData(ICharactersRepository charactersRepository, IHeaderCustomerGUID customerGuid, EconomyOptions economyOptions,
            RevisionlessSaveMonitor revisionlessSaves = null)
        {
            this.charactersRepository = charactersRepository;
            customerGUID = customerGuid.CustomerGUID;
            this.economyOptions = economyOptions;
            this.revisionlessSaves = revisionlessSaves ?? RevisionlessSaveMonitor.Shared;
        }

        public async Task<UpdateCharacterDataResponse> Handle()
        {
            UpdateCharacterDataResponse successAndErrorMessage = new UpdateCharacterDataResponse();
            successAndErrorMessage.Success = true;

            try
            {
                // One transaction: quests, inventory and stats are saved together. A missing section is
                // refused rather than treated as empty, which would wipe the bag. The economy revision
                // guard (ExpectedRevision / RequireExpectedRevision) refuses only the bag, as it did when
                // these were separate saves: quests and stats are not economy state and still commit.
                long? expectedRevision = ExpectedRevision >= 0 ? ExpectedRevision : null;
                long? saveSeq = SaveSeq > 0 ? SaveSeq : null;
                if (expectedRevision == null)
                {
                    revisionlessSaves.Record(RevisionlessSaveMonitor.CharacterData, economyOptions.RequireExpectedRevision);
                }
                else
                {
                    revisionlessSaves.RecordWithRevision();
                }
                UpdateCharacterDataResponse result = await charactersRepository.UpdateCharacterData(customerGUID, CharacterName,
                    CharQuests, CharInventory, CharStats, OwnerToken, ZoneInstanceID, expectedRevision, economyOptions.RequireExpectedRevision, saveSeq);

                successAndErrorMessage.NewEconomyRevision = result.NewEconomyRevision;
                successAndErrorMessage.InventorySaveSeq = result.InventorySaveSeq;
                successAndErrorMessage.ReasonCode = result.ReasonCode;

                if (result.ReasonCode == "stale_owner")
                {
                    // A claim committed after the controller's owner check: nothing was written. Reported exactly
                    // as the controller reports a stale owner, so the zone server handles both the same way.
                    successAndErrorMessage.Success = false;
                    successAndErrorMessage.ErrorMessage = "stale_owner";
                }
                else if (result.ReasonCode == "stale_zone")
                {
                    // Success stays true, as in UpdateCharacterStats: the caller must not retry a write
                    // that was refused because a newer zone owns the character.
                    successAndErrorMessage.ErrorMessage = "stale_zone";
                }
                else if (!result.Success)
                {
                    successAndErrorMessage.Success = false;
                    successAndErrorMessage.ErrorMessage = $"UpdateCharacterData failed: {result.ReasonCode}";
                }
            }
            catch (Exception ex)
            {
                successAndErrorMessage.ErrorMessage = ex.Message;
                successAndErrorMessage.Success = false;
            }

            return successAndErrorMessage;
        }
    }
}
