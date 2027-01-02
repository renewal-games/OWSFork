# MVP v1 Hardening Spec

Fix plan derived from the pre-MVP audit, ordered by expected player impact. Each item states the
defect, the fix, the blast radius if we ship without it, and what "done" means.

Scope note: the Character Persistence and Instance Management APIs bind to `127.0.0.1` on the
Hetzner host (`src/docker-compose.hetzner-dev.yml`), so today network isolation — not application
auth — is what keeps untrusted callers out of the gold-writing endpoints. Several items below are
defense-in-depth against that assumption changing. Items 1, 2 and 6 are exploitable *without* it
changing.

---

## 1. Purchase state machine can pay out twice (P0)

**Defect.** `PlayerShopsRepository.ConfirmDelivery` and `ResolveUndelivered` both read the purchase
row with `PlayerShopQueries.GetPurchaseByOperationId`, a plain `SELECT` with no row lock. Both can
observe `State = 'paid'`. They then serialize on the buyer's character lock, but the loser proceeds
on its stale read: `ConfirmDelivery` grants the item via `ReplaceInventory` and commits, then
`ResolveUndelivered` refunds the gold, restocks the listing, and its guarded
`UPDATE ... AND State = 'paid'` matches zero rows — which nobody checks — and commits anyway.

Net result: item delivered, gold refunded, stock returned for resale. Three-way value creation from
one purchase.

**Fix.**
- Add `GetPurchaseByOperationIdForUpdate` (`SELECT ... FOR UPDATE`) and use it in both transitions.
  Keep the unlocked variant for `Purchase`'s replay probe and `GetOperationResult`, which are
  read-only and run outside a transaction.
- Treat the terminal `UPDATE` as an assertion: capture rows affected from `MarkPurchaseDelivered` /
  `MarkPurchaseRestocked` and roll back when it is not exactly 1. Belt and braces on top of the lock.

**Files.** `src/OWSData/SQL/PlayerShopQueries.cs`, `src/OWSData/Repositories/Implementations/Postgres/PlayerShopsRepository.cs`

**Done when.** Two concurrent calls against one `OperationId` produce exactly one of
{delivered, restocked}; the loser returns `already_resolved` and writes nothing.

---

## 2. Inventory saves are neither atomic nor visible to the economy protocol (P0)

**Defect, part A (durability).** `CharactersRepository.UpdateCharacterInventory` deletes every
`CharInventoryItems` row and re-inserts them one at a time on an auto-committing connection. No
transaction. A crash, timeout, or one bad row mid-loop leaves a truncated bag with no rollback.
`PlayerShopsRepository.ReplaceInventory` performs the identical operations correctly inside a
transaction — the ordinary save path simply never got the same treatment, and it is the highest
frequency write in the system.

**Defect, part B (the surviving dupe vector).** The same method takes no lock on the character row
and never bumps `EconomyRevision`. `UpdateCharacterCurrency` was fixed to do both; inventory was
not. So a shop `Purchase` can read the bag under lock and commit, and a routine autosave carrying
the *pre-trade* bag lands immediately after and clobbers it — duplicating or destroying items with
no revision guard firing. Every optimistic check in PlayerShops is bypassed by the most common
write in the game.

**Fix.**
- Wrap the rewrite in a transaction and take `FOR UPDATE` on the character row for its duration, so
  it serializes against `Purchase` / `ClaimEscrow` / `VendorTrade`.
- Add an **opt-in** `ExpectedRevision` to the request. When supplied, verify it under the lock and
  reject a stale snapshot with `stale_revision`; when absent, preserve today's last-write-wins
  behaviour so existing UE clients keep working.
- Bump `EconomyRevision` **only** when the caller supplied one. Bumping unconditionally would
  invalidate the zone server's cached revision on every autosave and make every subsequent shop op
  fail `stale_revision` for clients that do not read the new value back.
- Return the post-write revision, mirroring `UpdateCharacterCurrencyResponse`, so the client can
  adopt the protocol incrementally.

Serialization alone does **not** fix part B — a stale snapshot still wins after the lock is
released. The `ExpectedRevision` check is what actually closes it, and that requires a matching
UE-side change to send the value. This spec lands the backend half in a backward-compatible shape.

**Files.** `src/OWSData/SQL/PlayerShopQueries.cs`, `src/OWSData/Models/Composites/`,
`src/OWSData/Repositories/Interfaces/ICharactersRepository.cs`,
`src/OWSData/Repositories/Implementations/{Postgres,MSSQL}/CharactersRepository.cs`,
`src/OWSCharacterPersistence/Requests/Characters/UpdateCharacter{Inventory,Data}Request.cs`

**Done when.** A failure part-way through the insert loop leaves the previous bag fully intact; a
caller sending a stale `ExpectedRevision` is rejected instead of clobbering.

**Follow-up (UE side, not in this change).** Have the zone server send `ExpectedRevision` on
inventory saves and resync from `NewEconomyRevision`. Until then part B remains open by design.

**Closing part B (backend half landed).** `OWSEconomyConfig:RequireExpectedRevision` makes the
guard mandatory: `UpdateCharacterInventory`, `UpdateCharacterCurrency` and the inventory half of
`UpdateCharacterData` refuse a write that omits `ExpectedRevision` with `revision_required` instead
of writing it last-write-wins. `UpdateCharacterData` now accepts `ExpectedRevision` too and returns
`NewEconomyRevision`/`ReasonCode` for its bag write. `0` is a real revision (the column default),
so the zone server must send it rather than omit it. Rollout:
1. Zone server sends `ExpectedRevision` from `GetEconomyRevision()` on every bag and wallet save
   (autosave timers, logout/disconnect/travel flushes, `TradeActor`), adopts `NewEconomyRevision`,
   and on `stale_revision` resyncs and recomputes rather than resending.
2. Then set `RequireExpectedRevision` to `true`. Turning it on first rejects every autosave.

Guild storage (OWSGuild, code issue #188) does not depend on this rollout. A deposit or withdrawal
rewrites the bag in the database, and the revision cannot protect it: a currency save advances the
shared `EconomyRevision` without reloading the bag, so a zone server can then save its older bag, or
build a shop write from it, under a fresh revision. A transfer is therefore refused with `in_world`
(`FailedPrecondition`) while a zone server may hold the character: its `CharacterOwners` owner was
confirmed within the 8 s lease or is handing over, it has a `CharOnMapInstance` row, or it sent a
position in the last minute. A transfer that goes ahead replaces the owner token with one nobody
holds, so a copy that still exists (a session whose late saves would still land, a zone server that
stopped confirming) gets `stale_owner` on every bag, wallet and shop write, and the next claim loads
the changed bag. Storage in the world needs the zone server to make the transfer itself, against the
bag it holds; that is not built yet. Each transfer carries `guild_storage_transfer_id`, and its
receipt commits with it, so a retried request returns success without moving the items twice. The
receipt belongs to the account: the same ID sent after the session switched characters is refused
with `transfer_id_reused`. A withdrawal is refused with `bag_displaced` while the bag has rows outside
its slots and the 13 equipment slots, since the zone server moves those into free slots when it next
loads the bag. It also moves an equipped item there when the item no longer fits its equipment slot,
which the backend cannot tell, so a withdrawal leaves one bag slot free per equipped item or is
refused with `inventory_full`. A deposit of an item the player locked (`bLocked` in `CustomData`) is
refused with `item_locked`, as the game refuses to trade, sell or drop one. A
transfer for a character with more than one `CharInventory` row is refused with
`multiple_inventories`, as the whole-bag saves refuse it: the bag loads every row's items, and a
transfer works on one row, so it could fill a slot another row already uses.
The owner row stays locked from the lease check to the commit, so a `CheckOwners` renewal cannot
land in between; it waits and then reports the token as stale. A transfer for a character that has not
finished its first login (`bIsNewCharacter` in its `CharacterPersistentData`) is refused with
`first_login_pending`: that login builds a new bag and saves it over the stored one. The bag is the zone
server's 100 slots (`BagLayout`), not `CharInventory.InventorySize`, which still holds a legacy 16. A character
restore is refused with `guild_storage_transfer` when the character made a transfer after the
backup (`Characters.GuildStorageTransferSeq`), since putting its bag back would re-mint a deposit or
erase a withdrawal. A `RegisterGuild` stream stays bound to the session that opened it: before
each message it re-reads that session, and it ends with `Unauthenticated` once the session is gone,
expired, or has selected another character, and at the session's expiry.

`UpdateCharacterCurrency` also refuses negative gold, and gold above `OWSEconomyConfig:MaxGold`
when that is set (0 = uncapped), with `gold_out_of_range`.

---

## 3. `GetServerToConnectTo` does not bind the session to the character (P0)

**Defect.** `GetServerToConnectToRequest` accepts `UserSessionGUID` and `CharacterName` and never
relates them. `usersRepository` is injected and assigned in `SetData` — and never read. The handler
goes straight to `GetCharByCharName` → `JoinMapByCharName` → `AddCharacterToMapInstanceByCharName`.
Its own doc comment says `UserSessionSetSelectedCharacter` "MUST be called first"; nothing enforces
it.

Any caller can request a connection as any character by name, move that character's
`CharOnMapInstance` row, and force instance spin-ups by name. Even if the UE zone server
independently re-validates identity on connect, the DB-side placement and the spin-up amplification
stand on their own as grief/DoS vectors.

**Fix.** Load the session, require a live `UserGuid`, and require
`SelectedCharacterName == CharacterName` (case-insensitive) before any character work. Fail with a
message that names the missing step.

**Files.** `src/OWSPublicAPI/Requests/Users/GetServerToConnectToRequest.cs`

**Done when.** A request whose `CharacterName` differs from the session's selected character is
rejected before any DB mutation.

---

## 4. Persistence API service key is opt-in (P1 — done)

**Defect.** `OWS_REQUIRE_CHARACTER_WRITE_KEY` and `OWS_REQUIRE_SERVICE_KEY` could both be switched off,
leaving `X-CustomerGUID` — a non-secret present in every launcher config — as the only gate on
`UpdateAllPlayerPositions`, `AddQuestListToDatabase`, and on the other `api/Characters` routes for a
character with no owner row.

**Fix.** The persistence host's `RequireServiceKeyMiddleware` is always required and ignores
`OWS_REQUIRE_SERVICE_KEY`, which still applies to InstanceManagement. `OWS_REQUIRE_CHARACTER_WRITE_KEY`
is gone. A process with no `OWS_SAMSARA_SERVICE_KEY` rejects every caller, except in Development.

**Files.** `src/OWSCharacterPersistence/Controllers/CharactersController.cs`,
`src/OWSCharacterPersistence/Startup.cs`

**Done when.** Every `api/*` route on the service except `System/Status` returns 401 without the key,
whatever either flag says, and writes nothing.

---

## 5. `CreateShop` writes caller-supplied gold verbatim (P2)

**Defect.** `PlayerShopsRepository.CreateShop` writes `Gold = input.PostEscrowGold` — a pre-computed
wallet value straight from the request. Every sibling path recomputes gold from the freshly-locked
row and carries a comment saying why (`Purchase`, `ClaimEscrow`, `VendorTrade`). `CreateShop` is the
lone exception, making it an unconditional gold-set primitive: the one place in the economy where a
stale or wrong number wins outright rather than being caught.

Not player-exploitable while the endpoint stays behind the fail-closed service key and its
`ExpectedRevision` check, which is why this sits below the items above.

**Fix.** Recompute as `character.Gold - input.OpeningFeeGold` (the field already exists on
`CreateShopInput` and is otherwise unused), reject a negative fee as `bad_request` and an
unaffordable one as `insufficient_funds`.

**Files.** `src/OWSData/Repositories/Implementations/Postgres/PlayerShopsRepository.cs`

**Done when.** No economy write path takes a wallet value from its caller.

---

## 6. One malformed position entry drops the whole map's save (P2)

**Defect.** `UpdateAllPlayerPositionsRequest.Handle` splits a packed string and indexes
`PlayerDataValues[1..6]` unguarded, then calls culture-sensitive `float.Parse`. A short segment
throws `IndexOutOfRangeException`; a comma-decimal locale on the zone server host throws
`FormatException`. Either aborts the loop mid-way, so **every player after the bad entry** loses
their position save — and the exception escapes to a 500 rather than a `SuccessAndErrorMessage`.

**Fix.** Parse with `CultureInfo.InvariantCulture`, validate segment count, and isolate each entry
so one bad record is skipped and reported rather than taking the batch down.

**Files.** `src/OWSCharacterPersistence/Requests/Characters/UpdateAllPlayerPositionsRequest.cs`

**Done when.** A batch containing one malformed entry still persists every well-formed entry and
returns a non-throwing result describing what was skipped.

---

## Explicitly not doing

- **`CharacterSaveData.CharCurrency`** loads via the inventory query and its element type
  `CharacterCurrency` has no properties — nothing could ever have deserialized gold from it, so this
  is dead code, not live data loss. Delete during cleanup.
- **`UpdatePosition` Z+1** is applied once per load against a physics-reported position; there is no
  feedback loop and gravity settles it. Not a defect.
- **Guild on Postgres** calls stored procedures (`AddNewGuild`, `AddNewGuildMember`,
  `GetInitialGuildMembers`) that do not exist in any Postgres migration, so every guild write fails
  (logged and returned to the caller as an error). Broken — but OWSGuild is deliberately omitted from the
  deployment profile. Out of MVP scope; confirm the guild UI is disabled client-side.
- **TLS.** The deployment profile ships a Caddy TLS proxy for the public-facing services. Real gap
  only if `OWS_PUBLIC_API_DOMAIN` is unset while `OWS_API_BIND=0.0.0.0`. Config checklist, not code.

## Post-incident correction (item 3, 2026-08-12)

The unconditional session binding shipped in `024aaa9` broke PIE provisioning and was made opt-in
behind `OWS_REQUIRE_SESSION_CHARACTER_BINDING` (default off) in `e310ce6`. Cross-examination of that
incident corrected the diagnosis recorded in `e310ce6`'s commit message:

- The mechanism stated there ("the UE plugin does not send UserSessionGUID") came from
  `plugins/OWSPluginUE5` in this repo, which is **stale**. The shipping client
  (`ragna-remake/Plugins/OWSPlugin` in Perforce) has `UserSessionGUID` on
  `FTravelToLastZoneServerJSONPost`, populates it on both travel paths the game actually uses
  (`TravelToLastZoneServer`, `GetZoneServerToTravelTo`), and game code never calls
  `LaunchZoneInstance` at all. What actually rejected the shipping client was the
  **SelectedCharacterName requirement**: flows that skip the character-select screen (PIE
  provisioning) create sessions with `SelectedCharacterName = NULL`. The normal login-screen flow
  sets it and passed the check throughout.
- Consequence: enabling the flag likely requires **no client changes** — the enabled-mode check
  verifies session validity + character ownership by UserGUID, both of which the shipping client's
  flows can already satisfy. Verify by enabling on dev and running PIE; the client logs
  "no UserSessionGUID" client-side (`PlayerCharacterGASController.cpp:5292`) if a path still sends
  an empty session.
- Standing rule: diagnose client behaviour from the Perforce plugin copy, never from the repo
  bundle.

## Post-review amendments

Applied after code review of the implementation:

- **Item 2.** `UpdateCharacterData` no longer early-returns on an inventory failure. The three
  writes are separate transactions, so bailing left quests committed and silently dropped the stats
  save; it now completes the stats write and reports the inventory failure afterwards.
- **Item 6.** A batch with skipped entries now returns `Success = true` with the skips named in
  `ErrorMessage`. Returning false made a zone server that retries on `!Success` resend the whole map
  every tick without converging, since a malformed entry stays malformed. Exception text is no
  longer echoed to the caller.
- **Item 4.** An empty `X-Samsara-Service-Key` header now counts as absence rather than a wrong key,
  so a proxy that injects it blank does not get 401s under the permissive posture.
- **VendorTrade** (pre-existing work in the same diff): `OperationId` is validated non-empty *before*
  the replay probe — an omitted key meant every later trade replayed the first one's cached success
  while moving nothing — and the configurable gold cap now only blocks trades that increase gold, so
  a character already over the cap can still spend back down.

Known and accepted:

- **MSSQL is not supported at all** — Postgres is the only deployment target (see `AGENTS.md` →
  Data Access). The MSSQL repository implementations are dead code kept only so shared interfaces
  compile. `UpdateCharacterInventory` there hard-fails any call carrying `ExpectedRevision`
  (`revision_unsupported`) because no `EconomyRevision` column exists, and silently ignoring a
  caller's optimistic lock is precisely the failure mode this spec exists to remove. Loud failure is
  intended, and a review finding that treats it as a shipping regression is out of scope. Deleting
  `src/OWSData/Repositories/Implementations/MSSQL/` outright is reasonable future cleanup.
- **`FOR UPDATE` hold time.** The inventory save holds a per-character row lock for its whole
  transaction. Contention is per-character, not global, so this is a throughput cost rather than a
  correctness one. The bag itself is one statement (`PostgresQueries.ReplaceInventoryItems`) that
  writes only the slots that changed.
- **`PostEscrowGold`** is now unread but stays on the wire for client compatibility. Remove it from
  `CreateShopInput` once the client stops sending it.

## Verification

Static review only — no builds run, per project convention. Nothing here is exercised by an
automated test today; the concurrency items (1, 2) need a manual two-client check against the dev
stack before launch.
