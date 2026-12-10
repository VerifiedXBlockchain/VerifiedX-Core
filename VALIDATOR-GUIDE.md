# Running a VerifiedX validator safely

This guide covers the operating mistakes that put a validator's bond at risk. Read it before you run a bonded
validator on mainnet.

## Why this matters

A validator bonds 5,000 VFX. VerifiedX is adding slashing in stages (trust model of 3 December 2026, section 7).
Once burning is live, a proven offence costs the **whole bond** and ejects the address for good. Burning is not
live yet: the first stages only record evidence. The offences are acts proven by two signatures of the
validator's own key:

- a caster attesting two different blocks at one height;
- a validator signing two election records for one rung;
- breaking a finality signing rule (once finality exists).

Downtime, slowness, a missed vote and refusing to sign are **never** slashed.

An honest node never makes these signatures. The three ways an honest operator can still make them are all
operating mistakes, covered below.

## The rules

1. **One key, one machine.** Never run the same validator key on two machines at once, for fail-over or for any
   other reason. Two machines with one key can each sign a different block at the same height, and that is the
   evidence of an offence.
2. **Never restore an old image of a validator.** A machine restored from an old disk image or backup has
   forgotten what it signed since then. It can sign again at a height it already signed. The node cannot detect
   this, because the restored chain and the restored signing record agree with each other. Know whether you or
   your host can snapshot-restore your machine (a cloud volume snapshot, a VM backup, a hypervisor revert or clone
   that includes memory): a restored disk with an old signing record is how an honest operator ends up making a
   false resume statement and losing the bond. A revert that includes memory does not even restart the node, so
   nothing in the node can notice it.
3. **Moving a validator to a new machine:**
   1. stop the old node and wait for it to exit;
   2. copy its **current** data folder, including the config folder that holds the signing record;
   3. start the new node;
   4. never start the old one again with that key.
4. **Never run a bonded key on a drill or test chain.** A drill started from a copy of mainnet shares mainnet's
   genesis. Signed messages name their network, so evidence does not cross between networks that run under
   different names, but a drill run under mainnet's name is mainnet for that purpose.
5. **Test on testnet.** Do not call ceremony or key-share routes (the FROST `/frost/...` routes) on mainnet to
   test them. Calls that a node did not expect will be refused. Once the key-share offences exist, a validator
   that sends a ceremony message it has no right to send will lose its whole bond on the first offence.
6. **Do not use the clear commands on a running validator.** `ClearAttestationGuard` and a full local wipe make the
   node **forget what it has signed**: today it can then sign a different block at a height it already signed. Use
   them only with the validator stopped and kept out of signing for at least a day. A planned change will make a
   cleared record start a waiting window in which the node signs nothing slashable; until that ships, the waiting is
   yours to keep. `ClearMembershipRecord` clears membership records only, not what the node signed.
7. **After a restart, the node waits.** Each start (once slashable signing is live) the node signs nothing slashable
   for 13 blocks above its synced tip. If every caster restarted at once and the chain cannot move, resume each one
   with `/resumeafterrestart,not-restored-or-copied` in the console or the `ResumeAfterRestart` operator route of the
   wallet API. By resuming you state that this node's disk was not restored from a snapshot or backup, and that no
   other copy of its key or signing record exists that may have signed. Make it only when that is true: a false
   statement can cost your bond. Restart casters one at a time, the next only once the previous one's Health shows
   `Casting` true again.
8. **Keep your validator key off machines you do not control.** A stolen key can sign anything, and a theft of the
   key looks the same as the validator's own act.

## Leaving

**Today, on every network:** an exit unlocks your stake 1,200 blocks after the exit transaction is mined. A
heartbeat or registration during that wait cancels the exit and keeps the stake bonded, so stop your node's
heartbeats once you exit.

**Once a network switches on the validator seats** (`SeatPopulationHeight`, announced with the release that sets it):
- an exit from a seat is a request to leave the set of seats, served in order at a paced rate (about a hundredth of
  the seats a day);
- it cannot be withdrawn: a second exit, and a heartbeat or registration during the exit wait, are refused;
- your stake unlocks 1,200 blocks after your exit point, the change point at which your request is served;
- declaring S3C is a request to leave the public set in the same way, and your bond stays.

## Custody labels

- **Validator-secured:** a public vault. A signing threshold of the validator seats signs for it. Its Bitcoin is
  safe while no signing threshold of its key holders colludes.
- **Self-custodial:** an S3C vault, signed only by validators its owner runs.

The vault view in the API (`vbtcapi/VBTC/GetVaultBitcoin/{scUID}`) shows the label as `CustodyModel`.
