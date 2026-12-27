-- A join can precede the first position save by several minutes. Give existing
-- reservations the same grace as new ones when upgrading a live database.
ALTER TABLE CharOnMapInstance ADD COLUMN IF NOT EXISTS ReservedAt TIMESTAMPTZ NOT NULL DEFAULT NOW();
