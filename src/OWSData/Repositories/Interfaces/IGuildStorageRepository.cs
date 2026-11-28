using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using OWSData.Models.Composites;

namespace OWSData.Repositories.Interfaces
{
    /// <summary>
    /// Guild storage, persisted and moved only by the server. Postgres-only.
    /// </summary>
    public interface IGuildStorageRepository
    {
        /// <summary>
        /// The storage and members of <paramref name="caller"/>'s guild; null when the character is not the caller's user's
        /// or is in no guild.
        /// </summary>
        Task<GuildStorageSnapshot> GetSnapshotForCharacter(GuildStorageCaller caller);

        /// <summary>
        /// Moves <paramref name="items"/> between <paramref name="caller"/>'s bag and guild storage in one transaction: a
        /// deposit debits the bag and credits storage, a withdrawal the reverse. The character must belong to the caller's
        /// user and be a member of the guild <paramref name="guildGuid"/>. All or nothing: any refusal writes nothing.
        /// </summary>
        Task<GuildStorageTransferResult> Transfer(GuildStorageCaller caller, Guid guildGuid, bool deposit,
            IReadOnlyList<GuildStorageTransferItem> items);
    }
}
