-- Map L_Foraas_AI: the new Foraas port town level, cooked into the game and listed in the staff teleport menu. Each
-- customer that has L_Foraas gets it, with the same size, mode, player caps and empty-shutdown time.
--
-- Idempotent: safe to run more than once.
INSERT INTO Maps (CustomerGUID, MapName, ZoneName, MapData, Width, Height, WorldCompContainsFilter, WorldCompListFilter,
                  MapMode, SoftPlayerCap, HardPlayerCap, MinutesToShutdownAfterEmpty)
SELECT DISTINCT ON (F.CustomerGUID)
       F.CustomerGUID, 'L_Foraas_AI', 'L_Foraas_AI', NULL, F.Width, F.Height, F.WorldCompContainsFilter,
       F.WorldCompListFilter, F.MapMode, F.SoftPlayerCap, F.HardPlayerCap, F.MinutesToShutdownAfterEmpty
FROM Maps F
WHERE F.MapName = 'L_Foraas'
  AND NOT EXISTS (SELECT 1 FROM Maps A WHERE A.CustomerGUID = F.CustomerGUID AND A.MapName = 'L_Foraas_AI')
ORDER BY F.CustomerGUID, F.MapID;
