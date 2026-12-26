# vBTCb (vBTC.b on Base) — contract, tests and deployment

## What is here

| Path | What it is |
|---|---|
| `contracts/vBTCb.sol` | The current contract (V6). Deployed behind a UUPS proxy. |
| `contracts/legacy/vBTCbV5.sol` | The V5 source live behind the devnet proxy, kept unchanged (contract renamed) so the tests can upgrade a real V5 proxy to V6. Never deploy it. |
| `contracts/legacy/vBTCbV3.sol` | The V3 source that is live behind the Base mainnet proxy, kept unchanged (contract renamed) so the tests can upgrade a real V3 proxy. Never deploy it. |
| `contracts/legacy/vBTCbV4.sol` | The V4 source live behind the Base Sepolia proxy (`VBTCbV4.flattened.sol`), kept unchanged (contract renamed) so the tests can upgrade a real V4 proxy. Never deploy it. |
| `test/vBTCb.test.js` | Hardhat tests for V6: the mint's VFX block, signature order, list changes behind the delay, the removal path, vetoes, the V5 → V6 upgrade and the storage layout. |
| `test/vBTCbV5.test.js` | The V5 tests, run against `legacy/vBTCbV5.sol`. |
| `scripts/deploy.js` | Deploys a **new** proxy (fresh network, e.g. Base Sepolia). |
| `scripts/prepare-upgrade.js`, `submit-upgrade.js`, `execute-upgrade.js` | Upgrade an **existing** proxy (Base mainnet). |
| `scripts/mint.js` | Manual `mintWithProof` with signatures you already have. |
| `VBTCbV6.flattened.sol` | `contracts/vBTCb.sol` (V6) with its imports inlined, for verifying the V6 implementation on BaseScan. |
| `.openzeppelin/<network>.json` | Records each deployed implementation's storage layout. Upgrades are checked against it. Keep it committed. |
| `VBTCbV5.flattened.sol` | `contracts/vBTCb.sol` with its imports inlined (`npx hardhat flatten contracts/vBTCb.sol`), for verifying the V5 implementation on BaseScan: solc 0.8.28, optimizer on with 200 runs, EVM cancun. `VBTCbV2`, `VBTCbV3`, `VBTCbV4` and `vBTCb.flattened.sol` (V3) are the earlier versions. |

### Deployed addresses

| Network | Proxy (what nodes and users use) | Notes |
|---|---|---|
| Base mainnet (8453) | `0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D` | V3 implementation `0xd2bB4BdA89A23c63eaaD464F15658845a2114Ffa`. Upgrade in place; never redeploy. |
| Base Sepolia (84532), devnet | `0xcb19DFF4Fa8B0B02D5551B2DB801f8814b976D0D` | V6, the devnet (Marigold) contract since 2026-12-12, a new proxy. Implementation `0xd12d5e102de1CBD3975013f4211584206A11ab51`: the floor on `burnForVfxExit` and seat signatures (`SEAT_SIGNATURES()` = 1). Replaced `0x4AEA219993cF1B0f8a7FC1CEb61242D33689f784` and `0x4798D1A558052c06e6432115ACF0Ef10C34a8DbC` (V6, both on the 2026-12-10 implementation `0x110E59244764DB0f5713280e2addA190b21B36D0`), which replaced `0x9a922F72d5F3c51690C76eACaeBB25258e71b538` (V5, implementation `0xA51a3C62a48B77fA7b8011d8aec6fb5b24F65934`), which replaced `0x19e41519CE1Dbe9cED703E406B8a6C728D2B7a30` (V4, no supply). |
| Base Sepolia (84532) | `0x3669EE313f9Aa14b9eBb787DfdB0E97Ca67A0510` | V4, the testnet contract. Implementation `0xa06e3B68B495e474B41595435675f94CF8e7C711`. Started with the three testnet seeds as both its validators and its casters. |
| Base Sepolia (84532) | `0x1154DDB476A38c01A389E1324121E15Df6703D19` | V3, carries supply from the pre-reset testnet chain. Replaced by the V4 proxy above; no longer used. |
| Base Sepolia (84532) | `0x969972475c375BE4c9Fe8fc47A9F7145ec63A97C` | Older, unused. |

## How V6 is governed

V6 follows the trust model of 3 December 2026: the contract's validator list is the VFX validator seats, and nothing
else approves anything. No owner, admin or pause key. Every message is EIP-712 typed data under the domain
`("vBTCb", "6", chainId, proxy)`, so no V5 signature is valid on V6.

| Action | Message type | Signatures needed | Waits the delay |
|---|---|---|---|
| Mint against a VFX lock | `Mint(to, amount, lockId, nonce, vfxHeight, vfxBlockHash)` | 2/3 of the validators | No |
| Refund a burn VFX cannot pay | `Refund(to, amount, burnId)` | 2/3 | No |
| Change the list (add and remove in one) | `ProposeValidatorChange(add[], remove[], vfxBlockHeight, adminNonce)`, then `executeValidatorChange()` by anyone | 2/3, and each new validator signs `AcceptSeat(validator, vfxBlockHeight, adminNonce)` for its own seat (`SEAT_SIGNATURES()` = 1; the first V6 build took a signature over the whole change) | Yes |
| Clear validators that went dark | `ProposeRemoval(validators[], vfxBlockHeight, adminNonce)`, then `executeRemoval()` | a majority | Yes |
| Upgrade the code | `ProposeUpgrade(implementation, adminNonce)`, then `executeUpgrade()` | 2/3 | Yes |
| Change the delay (48 hours to 30 days) | `ProposeUpgradeDelay(delay, adminNonce)`, then `executeUpgradeDelay()` | 2/3 | Yes |
| Cancel what is pending | `CancelPending(adminNonce)` or `CancelPendingKinds(kinds, adminNonce)`; bits: upgrade 1, delay 2, removal 4, list change 8 | the blocking minority: `validatorCount - requiredMintSignatures + 1` | No |

- **Signature order.** Signatures are counted in ascending order of their signers' addresses: one is counted only
  when its signer is a validator above the last one counted. Send them sorted. Malformed and unknown ones are skipped.
  Address lists in a change or a removal are ascending too.
- **The list** holds 3 to 1,000 validators. One list change is pending at a time; a pending one lapses 14 days after it
  became executable. At execution, a validator removed or seated meanwhile is left as it is.
  Core's validators take a validator off only once VFX no longer counts its seat (a slashed one sooner). A suspended seat
  still counts and can be back at any time, so it stays on the list. It counts as left 204,000 blocks (about a month) after
  its suspension; this can be sooner for one that had already been suspended in the month before. From
  `ExitClockTimeAwayHeight` only its times away are added up, until it has served that long without a break; before it the
  time it served in between counted too. With two validators off the list and back, a group with just under a third of the
  seats could block the list, and nobody could add the two again without that group.
  For the same reason, from `BaseListReferenceRuleHeight`, which new validators go on, and when, depends on what the list needs:
  one that leaves no group with less than a third of the seats enough to block it. The nodes do all of this by themselves; a new
  validator has nothing to set, to sign or to enter by hand, also after a restart.
  - While it runs, a new validator signs for its place ahead of time: every half hour it gives the validators on the list its
    signatures for the next change points, about five days on mainnet. When a change is made it also signs that it is there now.
    A validator on the list keeps them on disk, so it has them after a restart too.
  - All that are there go on. One that is away goes on only where the list needs it, by what it signed ahead of time, for it cannot
    sign for the list yet. Only where some have to wait (next point) does it make no difference who is there. With more than a third
    of all seats away at once the list can stand still until enough of them are back, as it would with all seats on it. If they do
    not come back, a majority of the list takes them off by hand (below).
  - Two or more that never signed, not ahead of time either, can make up to two of the others wait, until enough of the silent ones
    sign or another validator comes or goes: with those two on it the list would be no harder to block. One alone holds nobody back.
    Who waits is drawn, by the block at which the newest of the validators that are not on the list became one, and one that is away
    just then, but signed ahead of time, has the same chance as one that is there. Another new validator brings another draw, and when
    the newest goes on the list or gives up its place, the draw from before it holds again. Keeping silent brings none, and neither
    does being suspended and coming back.
  - One that has left goes off without waiting for the silent ones, with two exceptions: the list, with those that come on in the
    same change, would fall under two thirds of the seats; or seats are missing from the list, and without the one that left fewer
    could block it while as many signatures were needed. Which of those that left stays is then drawn, by a block that comes after
    they asked to leave. So keep the node of a validator that leaves running until it is off the list.
  - If more than 130 validators are due to come on and leave at once, none that is there waits for the silent ones: they go on, up to
    130 in one change, and with them those that are away where the list needs them.
  - From `ExitClockTimeAwayHeight` a validator that has been away can still have its seat and yet not be in the number of seats: its
    clock has run out, and a new validator can have its place in that number. While nothing else is due it stays on the list. When
    others come on or go off, such validators make room for them: all of them, or all but one where the list is no easier to block
    with that one, and never below two thirds of the seats. Once it signs again it takes its turn to be back in the number, and is
    put back on the list then. Nobody has to do anything for it.
  - If such validators are missing and validators come off the list, less than a third of all that have a seat could block the shorter
    list once they are back. Then the change waits for them: at the most until one that has left has waited for seven days, or until a
    new validator that goes on has. The 48 hours of the contract come after that. So look at the list, not at the days, before you
    stop the node of a validator that has left.
  - While nodes run the release before this one, a new validator on it counts as away, and the validators can judge a change beside
    silent ones differently. It then waits until two thirds of the list run the same release.
  While more than a third of the list is silent or refuses, nothing that needs 2/3 passes, not even taking off validators
  that count as left. It passes again once enough of them sign, or once a majority of the list has taken off those that are
  gone for good with `ProposeRemoval`. Name only validators that will not come back, and let every operator who signs name
  each of them in `NotSigningOnBase` too: otherwise that operator's node refuses or cancels a removal that names a validator
  which still has its seat, was suspended by an outage or shows life again, or that leaves under two thirds of the seats, or a
  list that is easier to block while other seats are missing from it.
  Nodes whose operator did not sign can still cancel it for those reasons, if they are enough for a veto. Do not wait until
  half of the list is gone: then no majority is left.
- **The casters** of V4 and V5 approve nothing. Their storage is kept and their functions are gone.
- **A mint names a VFX block.** `MintVfxBlock(lockId, vfxHeight, vfxBlockHash)` follows `MintExecuted`.

### Upgrading to V6

The proxy, balances, used lock ids, validators and admin nonce all stay. Upgrade with the proxy's own rules:
`prepare-upgrade.js`, sign, `submit-upgrade.js`, wait the delay, `execute-upgrade.js`.

- **Devnet (V5)**: `proposeUpgrade` with both groups under domain "4", wait 48 hours, `executeUpgrade`. A removal pending
  at the upgrade is carried out for its validators only.
- **Testnet (V4)**: the same; V6 keeps every V4 slot.
- **Base mainnet (V3)**: `upgradeWithValidatorApproval` straight to V6. There is no caster bootstrap on V6.
- **Core**: from `Globals.BaseBridgeV6Height` nodes sign the V6 messages (`CONTRACT_ABI_V6` in
  `VerifiedXCore/Bitcoin/Services/BaseBridgeService.cs`; a test keeps it equal to this build's ABI). Set that height on
  a network to a block mined after the upgrade executes there. Mints asked for between the two are refused by the
  contract and retried; none is lost.
- **The list has to catch up with the seats.** The first change of the list is made at the first change point after the V6 height, up to
  a day later: until then every new validator that is running signs for its place ahead of time. So set the V6 height soon after a
  change point (one every 7,200 blocks from `SeatPopulationHeight` on), not just before one: that leaves them most of a day for it, not
  minutes. One that is away the whole time counts as silent, and with several of those the first change can give a group with just under
  a third of the seats enough to block the list. So see that the validators that are due are running then. The nodes bring the list to all the seats, 130 in one change.
  More than 130 behind, the draw says who goes first, and a group with just under a third of the seats can be lucky: with it on the
  list and enough of the others still off, it could block everything from then on, the second change too.
  So `BaseBridgeV6Height` goes to a block at which no more than 130 are due: the seats that are not on the contract, and the
  validators on it that have no seat. That can be counted only once the seats are kept, from `SeatPopulationHeight` on. Set the V6
  height in a later release than that one, and count first. If both have to go into one release, estimate the number from the
  active validators and stay well under 130. With more due, first add validators that have a seat to the list of the old contract
  (V3 has no limit, V4 and V5 hold 50).
- Commit the updated `.openzeppelin/<network>.json` after each upgrade.

## How V5 is governed

There is no owner. The deployer account gets no rights. Two groups sign, and every message is EIP-712 typed data
under the domain `("vBTCb", "4", chainId, proxy)`:

- the **validators**: registered vBTC validators, 3 to 50;
- the **casters**: the VFX caster committee, 3 to 10. A key may be on both lists and then counts for both.

"Both" below means 2/3 of the validators (at least 2) **and** more than half of the casters, from one list of
signatures. However many validator seats one party holds, it cannot mint or change anything without the casters, and
the casters cannot without the validators.

| Action | Message type | Signatures needed |
|---|---|---|
| Mint against a VFX lock | `Mint(to, amount, lockId, nonce)` | both |
| Add validators | `AddValidators(validators[], vfxBlockHeight, adminNonce)` | both, and each new validator signs the same message itself |
| Remove validators | `RemoveValidators(validators[], vfxBlockHeight, adminNonce)` | both |
| Change the casters | `UpdateCasters(add[], remove[], vfxBlockHeight, adminNonce)` | both, and each new caster signs the same message itself |
| Propose removing validators or casters that went dark | `ProposeRemoval(validators[], casters[], vfxBlockHeight, adminNonce)` | more than half of each group, or 2/3 of the validators alone |
| Propose a code upgrade | `ProposeUpgrade(implementation, adminNonce)` | both |
| Propose a new upgrade delay | `ProposeUpgradeDelay(delay, adminNonce)` | both |
| Cancel what is pending | `CancelPending(adminNonce)` | either group's blocking minority: `validatorCount - requiredMintSignatures + 1` validators, or `requiredCasterVetoSignatures()` casters |
| Cancel some kinds of what is pending (V5) | `CancelPendingKinds(kinds, adminNonce)`, `kinds` = bits `PENDING_UPGRADE` 1, `PENDING_UPGRADE_DELAY` 2, `PENDING_REMOVAL` 4 | either group's blocking minority |
| Replace casters that went dark (V5) | `ReplaceCasters(remove[], add[], vfxBlockHeight, adminNonce)`; waits `upgradeDelay()` as a pending removal | 2/3 of the validators, and each new caster signs the same message itself |
| Refund a burn VFX cannot pay (V5) | `Refund(to, amount, burnId)`, `burnId` = the burn's Base transaction hash; once per burn | both |

- No group short of 2/3 can change the validators at once, so none can remove the others and become 2/3 of what is left.
- If so many validators or casters go dark that the approval can no longer be reached, a proposal removes them: a
  majority of each group, or 2/3 of the validators when the casters are the ones gone. The removal waits
  `upgradeDelay()`, then anyone runs `executeRemoval()`. Meanwhile either group's blocking minority can cancel it, so
  neither group can use it against the other while the other is running. VFX nodes do this themselves: a member's node
  signs and, in its turn, sends `cancelPending` for a pending removal that names a caster still in the committee or a
  validator still seen on VFX (validators and casters both, so stopping the veto means keeping both offline for the whole
  delay).
- A proposed upgrade waits `upgradeDelay()` (48 hours until changed) and is then executed by anyone with
  `executeUpgrade()`. Holders who disagree have that long to burn and exit.
- The delay can be set between 48 hours and 30 days. The change itself waits the current delay.
- A pending upgrade, delay change or removal lapses 14 days after it became executable; a lapsed one can be
  replaced by a new proposal.
- The set stays between 3 and 50 validators and 3 to 10 casters. Each admin message carries `adminNonce`, so a
  signature set is used once.
- V5: every state-changing function runs only through the proxy (the implementation contract accepts nothing), and no
  approval is met with fewer than 3 validators.
- V5: each seat records the `adminNonce` it was given at (`validatorSince`, `casterSince`), and a pending removal records
  the nonce it was proposed at (`pendingRemovalNonce`). `executeRemoval` leaves out a member seated after the proposal,
  so a member removed and admitted again is not removed by the older proposal.
- V5: if so many casters go dark that `updateCasters` can no longer be approved, `proposeCasterReplacement` lets 2/3 of
  the validators name the casters to remove and those to seat (each newcomer signing its own seat). It is a pending
  removal: it waits `upgradeDelay()`, `executeRemoval()` carries it out, and either group's blocking minority cancels it,
  so casters that are still live can always stop their own replacement. It never seats more casters than it removes,
  so the validators alone cannot grow a caster majority of their own, and VFX nodes veto one that would seat a key
  outside the VFX caster committee. This is how Base follows a caster committee that VFX re-elected after an outage. A
  newcomer the casters seated during the delay (and perhaps removed again) is left as they made it.
- V5: a removal proposed before V5 is never executed (V4 kept no seat nonces, so V5 cannot tell a member admitted again
  under V4); a new proposal may replace it at once.
- V5: `burnForBTCExit` takes at least `MIN_BTC_EXIT_SATS` (25,186 sats, the smallest part a VFX vault pays in an exit
  to Bitcoin). `burnForBTCExitWithMinPayout(amount, btcDestination, minPayoutSats)` also emits `BTCExitMinPayout`, the
  least the holder accepts after Bitcoin fees, right after `BTCExitBurned`.

## Setup and tests

```cmd
cd C:\Users\Aaron\Documents\GitHub\VerifiedX-Core\deploy
npm install
npx hardhat compile
npx hardhat test
```

## Deploy a new proxy (Base Sepolia)

1. Get the Base address of each validator and of each caster in the network's caster committee:
   `GET http://<validator-ip>:<port>/wallet/api/base-address/<validatorVfxAddress>`
2. Deploy (any funded account pays; get Sepolia ETH from https://www.alchemy.com/faucets/base-sepolia):
   ```cmd
   set DEPLOYER_PRIVATE_KEY=0x...
   set VALIDATORS=0xA...,0xB...,0xC...
   set CASTERS=0xD...,0xE...,0xF...
   npx hardhat run scripts/deploy.js --network baseSepolia
   ```
3. Put the proxy into `BaseBridgeService` as that network's contract, and leave the old one in `WrittenOnTestNetworks`. A node that runs
   the release then uses the new one, whichever address Core wrote into its `config.txt` earlier; an address of the
   operator's own is kept. To try the proxy before a release, set `BaseBridgeContract=<proxy>` in `config.txt` and restart.
4. Commit the updated `.openzeppelin/base-sepolia.json`.

## Upgrade an existing proxy (Base mainnet)

The proxy address, balances, used lock ids and validators all stay. Only the implementation behind the proxy changes.

1. **Prepare**: checks the storage layout against `.openzeppelin/base.json`, deploys the new implementation and
   writes `upgrade-request.baseMainnet.json` with the exact hash to sign.
   ```cmd
   set DEPLOYER_PRIVATE_KEY=0x...
   set PROXY_ADDRESS=0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D
   npx hardhat run scripts/prepare-upgrade.js --network baseMainnet
   ```
2. **Sign**: each validator on the contract signs on its own node, which holds the key. The node reads the
   contract's version and admin nonce itself, and returns the implementation's code hash to check against the
   build reviewed. The route answers localhost only (port 7294 on mainnet, 17294 on testnet), and only a request
   that carries the node's operator token: the contents of the file `operator.token` in the node's config folder
   (`%LOCALAPPDATA%\RBX\Config` on Windows, `~/.local/share/RBX/Config` on Linux, `~/rbx/Config` on macOS),
   which only the node's own user can read:
   ```cmd
   curl -X POST http://127.0.0.1:7294/valapi/Validator/SignBaseAdminAction -H "X-Operator-Token: <contents of operator.token>" -H "Content-Type: application/json" -d "{\"Action\":\"UPGRADE\",\"Implementation\":\"0x...\"}"
   ```
   `UPGRADE` is the V3 message (EIP-191). On V4 the actions are `PROPOSE_UPGRADE` (with `Implementation`),
   `PROPOSE_UPGRADE_DELAY` (`DelaySeconds`), `PROPOSE_REMOVAL` (`Validators` and/or `Casters`, `VfxBlockHeight`) and `CANCEL_PENDING`.
   The `Digest` it returns must equal the hash in `upgrade-request.<network>.json`.
   A node signs `PROPOSE_REMOVAL` only for validators it no longer sees on VFX. For one that still runs on VFX but
   does not sign on Base, the operator names it in `NotSigningOnBase` as well (a list, each also in `Validators`):
   the node then signs, and does not veto that proposal on its account while it is pending.
3. **Submit**: verifies the signatures locally first and sends nothing if there are too few.
   ```cmd
   set SIGNATURES=0xsig1,0xsig2
   npx hardhat run scripts/submit-upgrade.js --network baseMainnet
   ```
   - On the V3 proxy this is `upgradeWithValidatorApproval` and the upgrade happens immediately. This is the
     one and only upgrade without a delay: V4 removes that function.
   - On a V4 proxy this is `proposeUpgrade`; the script prints when it becomes executable.
4. **Execute** (V4 only, after the delay, anyone):
   ```cmd
   npx hardhat run scripts/execute-upgrade.js --network baseMainnet
   ```

The V3 → V4 upgrade changes the mint message from V3's packed hash to EIP-712. VFX nodes read `MESSAGE_VERSION()`
from the contract and sign the form it reads, so mints carry on across the upgrade without a gap.

The upgraded proxy has no casters yet. On V5 nothing is approved until it has 3: not a mint, not a validator change,
not an upgrade. The one thing that passes is `updateCasters` adding casters (no removals) on 2/3 of the validators,
each new caster signing its own seat. The casters are added from `BaseBridgeV4Height` by the validators' own sync,
which sends the caster change first, so mints pause from the upgrade until that change goes through. Collect the
bootstrap signatures in advance to keep the pause short. The bootstrap is only as honest as the validators who sign it:
2/3 of them choose the first three casters (as on V3, where they mint alone). After that nothing passes without the casters, and the list
can no longer drop below 3.

### Upgrading to V5

- **Base Sepolia (V4)**: `proposeUpgrade` (both groups), wait 48 hours, `executeUpgrade`. No call data is passed.
  Don't propose a removal while it waits: a node's automatic veto uses `cancelPending`, which also drops the upgrade.
  A removal still pending at the upgrade is not executed on V5; propose it again afterwards.
- **Base mainnet (V3)**: straight to V5 with `upgradeWithValidatorApproval`, then the caster bootstrap above.
- Core's `CONTRACT_ABI` (`VerifiedXCore/Bitcoin/Services/BaseBridgeService.cs`) is V5's ABI; a test checks it.

## Testing the bridge (from a regular node)

### A. Get your Base address
```
GET http://localhost:<port>/wallet/api/base-address/<yourVfxAddress>
```

### B. Fund your Base address
Send ETH on the matching Base network to the `0x...` address from step A (you pay gas for minting on Base).

### C. Lock vBTC on VFX
```
POST http://localhost:<port>/vbtcapi/VBTC/BridgeToBase
{
    "scUID": "<your-vbtc-contract-uid>",
    "ownerAddress": "<yourVfxAddress>",
    "amount": "0.001",
    "evmDestination": ""
}
```
Leave `evmDestination` empty — it auto-derives from your VFX key.

### D. Wait for attestation
```
GET http://localhost:<port>/vbtcapi/VBTC/GetMintAttestation/<lockId>
```
Poll until status is "Ready".

### E. Mint on Base
Use the mint helper script:
```cmd
set DEPLOYER_PRIVATE_KEY=0xYourBasePrivateKey
set PROXY_ADDRESS=0xYourProxyAddress
set MINT_TO=0xYourBaseAddress
set MINT_AMOUNT=100000
set MINT_LOCK_ID=lockIdFromAttestation
set MINT_NONCE=12345
set MINT_SIGS=0xsig1,0xsig2
npx hardhat run scripts/mint.js --network baseSepolia
```

### F. Verify balance
```
GET http://localhost:<port>/wallet/api/btc/base-balances
```
