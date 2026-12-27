using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using OWSData.Models.Composites;

namespace OWSData.Repositories.Interfaces
{
    public interface IPlayerShopsRepository
    {
        // CreateShop, Purchase, ConfirmDelivery and ClaimEscrow: ownerToken is the caller's CharacterOwners token. They
        // refuse with stale_owner when the character has an owner and ownerToken is neither that owner nor the one a
        // running handover replaced; no token never matches an owner.
        Task<PlayerShopResult> CreateShop(Guid customerGUID, CreateShopInput input, Guid? ownerToken = null);
        Task<IEnumerable<PlayerShopView>> GetShopsForZone(Guid customerGUID, string zoneName);
        Task<PlayerShopView> GetShopSnapshot(Guid customerGUID, long playerShopID);
        Task<IEnumerable<PlayerShopView>> GetShopsForOwner(Guid customerGUID, int ownerCharacterID);
        Task<PurchaseResult> Purchase(Guid customerGUID, PurchaseInput input, Guid? ownerToken = null);
        Task<SuccessAndErrorMessage> ConfirmDelivery(Guid customerGUID, ConfirmDeliveryInput input, Guid? ownerToken = null);
        // The same check for the purchase's buyer, but only when ownerToken is given: a refund without one is not checked.
        Task<ResolveUndeliveredResult> ResolveUndelivered(Guid customerGUID, Guid operationId, Guid? ownerToken = null);
        Task<IEnumerable<PendingDeliveryView>> GetPendingDeliveries(Guid customerGUID, int buyerCharacterID);
        Task<PlayerShopResult> CloseShop(Guid customerGUID, Guid operationId, long playerShopID, int ownerCharacterID);
        Task<IEnumerable<PendingClaimView>> GetPendingClaims(Guid customerGUID, int ownerCharacterID);
        Task<ClaimEscrowResult> ClaimEscrow(Guid customerGUID, ClaimEscrowInput input, Guid? ownerToken = null);
        Task<VendorTradeResult> VendorTrade(Guid customerGUID, VendorTradeInput input, Guid? ownerToken);
        Task<PlayerTradeResult> PlayerTrade(Guid customerGUID, PlayerTradeInput input);
        Task<OperationResultView> GetOperationResult(Guid customerGUID, Guid operationId);
        Task<OperationResultView> AbandonOperation(Guid customerGUID, Guid operationId);
    }
}
