-- Map L_Foraas2: the current name of the Foraas port town level that AddForaasAIMap_2026-11-28.sql added as
-- L_Foraas_AI. Each customer that has L_Foraas gets it, with the same size, mode, player caps and empty-shutdown time.
-- The old L_Foraas_AI row stays.
--
-- A customer that already has a zone named L_Foraas2 keeps its row unchanged. The check is on ZoneName because zones
-- are looked up by that name and the lookup fails on two rows.
--
-- Idempotent: safe to run more than once.
INSERT INTO Maps (CustomerGUID, MapName, ZoneName, MapData, Width, Height, WorldCompContainsFilter, WorldCompListFilter,
                  MapMode, SoftPlayerCap, HardPlayerCap, MinutesToShutdownAfterEmpty)
SELECT DISTINCT ON (F.CustomerGUID)
       F.CustomerGUID, 'L_Foraas2', 'L_Foraas2', NULL, F.Width, F.Height, F.WorldCompContainsFilter,
       F.WorldCompListFilter, F.MapMode, F.SoftPlayerCap, F.HardPlayerCap, F.MinutesToShutdownAfterEmpty
FROM Maps F
WHERE F.MapName = 'L_Foraas'
  AND NOT EXISTS (SELECT 1 FROM Maps A WHERE A.CustomerGUID = F.CustomerGUID AND A.ZoneName = 'L_Foraas2')
ORDER BY F.CustomerGUID, F.MapID;
