-- Issue #421. Run before and after repair. Zero means no action is needed.
-- To review candidates, replace COUNT(*) ... with
-- p.CustomerGUID, p.OperationId, p.PlayerShopID, p.BuyerCharacterID,
-- p.ItemIDTag, p.Quantity, p.ProceedsCredited, p.XpCredited
SELECT COUNT(*) AS paid_purchases_missing_buyer
FROM PlayerShopPurchases AS p
WHERE p.State = 'paid'
  AND NOT EXISTS (
      SELECT 1 FROM Characters AS c
      WHERE c.CustomerGUID = p.CustomerGUID AND c.CharacterID = p.BuyerCharacterID
  );
