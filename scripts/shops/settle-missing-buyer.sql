-- Manual repair for #421. First run count-missing-buyers.sql and review each
-- candidate. Load this file once, then in the SAME session call, for example:
-- SELECT pg_temp.settle_missing_buyer('<CustomerGUID>', '<OperationId>', 'proceeds');
-- Choose 'proceeds' to finalize the sale or 'item' to return the stock instead.
-- 'delivered' releases the existing proceeds, 'restocked' queues the item for
-- the seller's next claim. Neither delivers to or refunds the deleted buyer.
-- Record the choice separately since these are ordinary terminal states.
-- True means repaired. False means no eligible row. Recount after repairs.
CREATE OR REPLACE FUNCTION pg_temp.settle_missing_buyer(
    customer uuid, operation uuid, outcome text
) RETURNS boolean LANGUAGE plpgsql AS $$
DECLARE
    purchase PlayerShopPurchases%ROWTYPE;
    shop PlayerShops%ROWTYPE;
BEGIN
    IF outcome IS NULL OR outcome NOT IN ('proceeds', 'item') THEN
        RAISE EXCEPTION 'Choose proceeds or item';
    END IF;

    -- Match ResolveUndelivered's lock order. ClaimEscrow locks the shop before
    -- computing the amount reserved for all remaining paid purchases.
    SELECT * INTO purchase FROM PlayerShopPurchases p
    WHERE p.CustomerGUID = customer AND p.OperationId = operation AND p.State = 'paid'
      AND NOT EXISTS (SELECT 1 FROM Characters c
                      WHERE c.CustomerGUID = p.CustomerGUID AND c.CharacterID = p.BuyerCharacterID)
    FOR UPDATE;
    IF NOT FOUND THEN
        RETURN false;
    END IF;

    SELECT * INTO STRICT shop FROM PlayerShops
    WHERE CustomerGUID = customer AND PlayerShopID = purchase.PlayerShopID
    FOR UPDATE;

    IF outcome = 'item' THEN
        -- Older claims may already have paid out some of this shop's proceeds.
        -- Never take the backing for another buyer's outstanding purchase.
        IF shop.ProceedsGoldPending < (SELECT SUM(ProceedsCredited) FROM PlayerShopPurchases
                WHERE CustomerGUID = customer AND PlayerShopID = shop.PlayerShopID AND State = 'paid') THEN
            RAISE EXCEPTION 'Shop % no longer holds all paid proceeds', shop.PlayerShopID;
        END IF;

        -- Return through escrow, even if the shop is still open (claimable at close).
        UPDATE PlayerShopItems
        SET QuantityPendingReturn = QuantityPendingReturn + purchase.Quantity
        WHERE PlayerShopItemID = purchase.PlayerShopItemID AND PlayerShopID = shop.PlayerShopID;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Missing listing for purchase %', operation;
        END IF;

        UPDATE PlayerShops
        SET ProceedsGoldPending = ProceedsGoldPending - purchase.ProceedsCredited,
            MerchantXpPending = GREATEST(MerchantXpPending - purchase.XpCredited, 0)
        WHERE PlayerShopID = shop.PlayerShopID;
    END IF;

    -- GetPendingClaims skips claimed shops. Older shops could be marked
    -- claimed while still open, before this sale credited their escrow.
    IF shop.SettlementStatus = 'claimed' AND
       (outcome = 'item' OR shop.ProceedsGoldPending > 0 OR shop.MerchantXpPending > 0) THEN
        UPDATE PlayerShops SET SettlementStatus = 'partially_claimed', SettledAt = NULL
        WHERE PlayerShopID = shop.PlayerShopID;
    END IF;

    -- The sale already credited the shop. Removing the hold is enough to pay it.
    UPDATE PlayerShopPurchases
    SET State = CASE outcome WHEN 'item' THEN 'restocked' ELSE 'delivered' END,
        ResolvedAt = now()
    WHERE PurchaseID = purchase.PurchaseID;
    RETURN true;
END;
$$;
