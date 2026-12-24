const { expect } = require("chai");
const { ethers, upgrades, artifacts } = require("hardhat");
const { time, loadFixture } = require("@nomicfoundation/hardhat-network-helpers");
const fs = require("fs");
const path = require("path");

// V6 (trust model of 3 December 2026): the list is the VFX validator seats, approvals come from 2/3 of it alone, every
// change to the list waits the public delay, a mint names the VFX block it was signed at, and signatures are counted in
// ascending signer order. The V5 source and its tests are kept under legacy/ and test/vBTCbV5.test.js.

const HOUR = 3600;
const DAY = 24 * HOUR;
const PENDING_UPGRADE = 1n;
const PENDING_REMOVAL = 4n;
const PENDING_VALIDATOR_CHANGE = 8n;
const VFX_HASH = ethers.keccak256(ethers.toUtf8Bytes("vfx block 1000"));

const TYPES = {
    Mint: [
        { name: "to", type: "address" },
        { name: "amount", type: "uint256" },
        { name: "lockId", type: "string" },
        { name: "nonce", type: "uint256" },
        { name: "vfxHeight", type: "uint256" },
        { name: "vfxBlockHash", type: "bytes32" },
    ],
    ProposeValidatorChange: [
        { name: "add", type: "address[]" },
        { name: "remove", type: "address[]" },
        { name: "vfxBlockHeight", type: "uint256" },
        { name: "adminNonce", type: "uint256" },
    ],
    ProposeRemoval: [
        { name: "validators", type: "address[]" },
        { name: "vfxBlockHeight", type: "uint256" },
        { name: "adminNonce", type: "uint256" },
    ],
    ProposeUpgrade: [
        { name: "implementation", type: "address" },
        { name: "adminNonce", type: "uint256" },
    ],
    ProposeUpgradeDelay: [
        { name: "delay", type: "uint256" },
        { name: "adminNonce", type: "uint256" },
    ],
    AcceptSeat: [
        { name: "validator", type: "address" },
        { name: "vfxBlockHeight", type: "uint256" },
        { name: "adminNonce", type: "uint256" },
    ],
    CancelPending: [{ name: "adminNonce", type: "uint256" }],
    CancelPendingKinds: [
        { name: "kinds", type: "uint256" },
        { name: "adminNonce", type: "uint256" },
    ],
    Refund: [
        { name: "to", type: "address" },
        { name: "amount", type: "uint256" },
        { name: "burnId", type: "string" },
    ],
};

// V5's message types under its domain, for driving a V5 proxy before the upgrade.
const V5_TYPES = {
    Mint: [
        { name: "to", type: "address" },
        { name: "amount", type: "uint256" },
        { name: "lockId", type: "string" },
        { name: "nonce", type: "uint256" },
    ],
    ProposeUpgrade: TYPES.ProposeUpgrade,
    ProposeRemoval: [
        { name: "validators", type: "address[]" },
        { name: "casters", type: "address[]" },
        { name: "vfxBlockHeight", type: "uint256" },
        { name: "adminNonce", type: "uint256" },
    ],
};

const byAddress = (a, b) => (BigInt(a.address) < BigInt(b.address) ? -1 : BigInt(a.address) > BigInt(b.address) ? 1 : 0);
const ascending = (addrs) => [...addrs].sort((a, b) => (BigInt(a) < BigInt(b) ? -1 : BigInt(a) > BigInt(b) ? 1 : 0));

async function domainOf(token, version = "6") {
    const { chainId } = await ethers.provider.getNetwork();
    return { name: "vBTCb", version, chainId, verifyingContract: await token.getAddress() };
}

/** Signatures in ascending order of their signers' addresses, as V6 counts them. */
async function signSorted(token, signers, typeName, value) {
    const domain = await domainOf(token);
    const sorted = [...signers].sort(byAddress);
    return Promise.all(sorted.map((w) => w.signTypedData(domain, { [typeName]: TYPES[typeName] }, value)));
}

async function signOne(token, signer, typeName, value) {
    return signer.signTypedData(await domainOf(token), { [typeName]: TYPES[typeName] }, value);
}

function wallets(n) {
    return Array.from({ length: n }, () => ethers.Wallet.createRandom());
}

async function deployFixture() {
    const vals = wallets(3);
    const [, user] = await ethers.getSigners();
    const V6 = await ethers.getContractFactory("vBTCb");
    const token = await upgrades.deployProxy(V6, ["Verified Bitcoin on Base", "vBTC.b", vals.map((v) => v.address)], { kind: "uups" });
    await token.waitForDeployment();
    return { token, vals, user, V6 };
}

async function mint(token, signers, to, amount, lockId, nonce = 1n, vfxHeight = 1_000n, vfxBlockHash = VFX_HASH) {
    const sigs = await signSorted(token, signers, "Mint", { to, amount, lockId, nonce, vfxHeight, vfxBlockHash });
    return token.mintWithProof(to, amount, lockId, nonce, vfxHeight, vfxBlockHash, sigs);
}

/** `added` are wallets (each signs its own seat); `removed` are addresses. Both are sent in ascending order. */
async function proposeChange(token, signers, added, removed = [], height = 100n) {
    const addW = [...added].sort(byAddress);
    const value = { add: addW.map((a) => a.address), remove: ascending(removed), vfxBlockHeight: height, adminNonce: await token.adminNonce() };
    const sigs = await signSorted(token, signers, "ProposeValidatorChange", value);
    const own = await Promise.all(addW.map((a) => seatOf(token, a, height, value.adminNonce)));
    return token.proposeValidatorChange(value.add, value.remove, height, sigs, own);
}

/** A new validator's own signature: its seat alone at the VFX height and admin nonce (AcceptSeat). */
async function seatOf(token, wallet, vfxBlockHeight, adminNonce) {
    return signOne(token, wallet, "AcceptSeat", { validator: wallet.address, vfxBlockHeight, adminNonce });
}

async function changeNow(token, signers, added, removed = []) {
    await proposeChange(token, signers, added, removed);
    await time.increase(48 * HOUR);
    await token.executeValidatorChange();
}

async function cancelKinds(token, signers, kinds) {
    const sigs = await signSorted(token, signers, "CancelPendingKinds", { kinds, adminNonce: await token.adminNonce() });
    return token.cancelPendingKinds(kinds, sigs);
}

describe("vBTCb V6", function () {
    describe("initialize", function () {
        it("seeds the list with 2-of-3 approval, a 48 h delay and no caster group", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            expect(await token.getValidators()).to.deep.equal(vals.map((v) => v.address));
            expect(await token.requiredMintSignatures()).to.equal(2n);
            expect(await token.requiredVetoSignatures()).to.equal(2n);
            expect(await token.upgradeDelay()).to.equal(BigInt(48 * HOUR));
            expect(await token.MAX_VALIDATORS()).to.equal(1_000n);
            expect(await token.MESSAGE_VERSION()).to.equal(6n);
            for (const name of ["updateCasters", "proposeCasterReplacement", "addValidatorBatch", "removeValidatorBatch", "getCasters", "isCaster"])
                expect(token.interface.getFunction(name), name).to.equal(null);
        });

        it("refuses fewer than 3 validators, a zero address or a repeat", async function () {
            const V6 = await ethers.getContractFactory("vBTCb");
            await expect(upgrades.deployProxy(V6, ["n", "s", wallets(2).map((v) => v.address)], { kind: "uups" })).to.be.revertedWithCustomError(V6, "NeedAtLeast3Validators");
            const [a, b] = wallets(2).map((v) => v.address);
            await expect(upgrades.deployProxy(V6, ["n", "s", [a, b, a]], { kind: "uups" })).to.be.revertedWithCustomError(V6, "AlreadyAValidator");
            await expect(upgrades.deployProxy(V6, ["n", "s", [a, b, ethers.ZeroAddress]], { kind: "uups" })).to.be.revertedWithCustomError(V6, "InvalidValidatorAddress");
        });
    });

    describe("mint", function () {
        it("mints with 2/3 of the validators and names the VFX block it was signed at", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            await expect(mint(token, vals.slice(0, 2), user.address, 50_000n, "lock-1"))
                .to.emit(token, "MintVfxBlock").withArgs("lock-1", 1_000n, VFX_HASH);
            expect(await token.balanceOf(user.address)).to.equal(50_000n);
            expect(await token.isLockIdUsed("lock-1")).to.equal(true);
            await expect(mint(token, vals, user.address, 1n, "lock-1")).to.be.revertedWithCustomError(token, "LockIdAlreadyUsed");
        });

        it("needs a VFX height and block hash", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            await expect(mint(token, vals, user.address, 1n, "l", 1n, 0n)).to.be.revertedWithCustomError(token, "InvalidVfxBlock");
            await expect(mint(token, vals, user.address, 1n, "l", 1n, 5n, ethers.ZeroHash)).to.be.revertedWithCustomError(token, "InvalidVfxBlock");
        });

        it("the signatures bind the VFX block: another height or hash does not pass", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            const value = { to: user.address, amount: 7n, lockId: "l", nonce: 1n, vfxHeight: 1_000n, vfxBlockHash: VFX_HASH };
            const sigs = await signSorted(token, vals, "Mint", value);
            await expect(token.mintWithProof(user.address, 7n, "l", 1n, 1_001n, VFX_HASH, sigs)).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            await expect(token.mintWithProof(user.address, 7n, "l", 1n, 1_000n, ethers.ZeroHash.replace(/0$/, "1"), sigs)).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            await token.mintWithProof(user.address, 7n, "l", 1n, 1_000n, VFX_HASH, sigs);
        });

        it("counts each signer once, in ascending order: a repeat or a signature out of order counts for nothing", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            const value = { to: user.address, amount: 9n, lockId: "o", nonce: 1n, vfxHeight: 1_000n, vfxBlockHash: VFX_HASH };
            const [lo, mid] = [...vals].sort(byAddress);
            const domain = await domainOf(token);
            const sLo = await lo.signTypedData(domain, { Mint: TYPES.Mint }, value);
            const sMid = await mid.signTypedData(domain, { Mint: TYPES.Mint }, value);
            await expect(token.mintWithProof(user.address, 9n, "o", 1n, 1_000n, VFX_HASH, [sLo, sLo, sLo])).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            await expect(token.mintWithProof(user.address, 9n, "o", 1n, 1_000n, VFX_HASH, [sMid, sLo])).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            // A malformed signature and a stranger's are skipped, not fatal.
            const stranger = await wallets(1)[0].signTypedData(domain, { Mint: TYPES.Mint }, value);
            await token.mintWithProof(user.address, 9n, "o", 1n, 1_000n, VFX_HASH, ["0x1234", stranger, sLo, sMid].sort(() => 0));
        });

        it("a V5 signature (domain version 4, the old Mint type) is not valid here", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            const v5Domain = await domainOf(token, "4");
            const value = { to: user.address, amount: 1n, lockId: "v5", nonce: 1n };
            const sorted = [...vals].sort(byAddress);
            const sigs = await Promise.all(sorted.map((w) => w.signTypedData(v5Domain, { Mint: V5_TYPES.Mint }, value)));
            await expect(token.mintWithProof(user.address, 1n, "v5", 1n, 1_000n, VFX_HASH, sigs)).to.be.revertedWithCustomError(token, "InsufficientSignatures");
        });

        it("refunds a burn once, with 2/3 of the validators", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            const value = { to: user.address, amount: 3n, burnId: "0xabc:1" };
            await token.refundBurn(user.address, 3n, "0xabc:1", await signSorted(token, vals.slice(0, 2), "Refund", value));
            expect(await token.isBurnRefunded("0xabc:1")).to.equal(true);
            await expect(token.refundBurn(user.address, 3n, "0xabc:1", await signSorted(token, vals, "Refund", value))).to.be.revertedWithCustomError(token, "BurnAlreadyRefunded");
        });
    });

    describe("exits take at least the smallest exit", function () {
        const BTC = "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq";
        const VFX = "x8NemQSjMUKXaLqbpVU6YNq4P2d6Jbcrra"; // a VFX testnet address

        it("a burn to VFX, like one to Bitcoin, is at least MIN_BTC_EXIT_SATS", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            await mint(token, vals.slice(0, 2), user.address, 100_000n, "lock-exit");
            expect(await token.MIN_BTC_EXIT_SATS()).to.equal(25_186n);
            await expect(token.connect(user).burnForVfxExit(25_185n, VFX)).to.be.revertedWithCustomError(token, "BelowSmallestExit");
            await expect(token.connect(user).burnForVfxExit(1n, VFX)).to.be.revertedWithCustomError(token, "BelowSmallestExit");
            await expect(token.connect(user).burnForVfxExit(0n, VFX)).to.be.revertedWithCustomError(token, "BelowSmallestExit");
            await expect(token.connect(user).burnForBTCExit(25_185n, BTC)).to.be.revertedWithCustomError(token, "BelowSmallestExit");
            await expect(token.connect(user).burnForVfxExit(25_186n, VFX)).to.emit(token, "VfxExitBurned").withArgs(user.address, 25_186n, VFX, 31337n);
            await expect(token.connect(user).burnForBTCExit(25_186n, BTC)).to.emit(token, "BTCExitBurned");
            expect(await token.balanceOf(user.address)).to.equal(100_000n - 2n * 25_186n);
        });

        it("a balance below the smallest exit is still sent on Base", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            const [, , other] = await ethers.getSigners();
            await mint(token, vals.slice(0, 2), user.address, 10_000n, "lock-small");
            await token.connect(user).transfer(other.address, 10_000n);
            expect(await token.balanceOf(other.address)).to.equal(10_000n);
        });
    });

    describe("changes to the list wait the delay", function () {
        it("a change is proposed by 2/3, waits upgradeDelay(), and anyone executes it", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            const more = wallets(3);
            await expect(proposeChange(token, vals.slice(0, 2), more)).to.emit(token, "ValidatorChangeProposed");
            expect(await token.validatorCount()).to.equal(3n);
            await expect(token.executeValidatorChange()).to.be.revertedWithCustomError(token, "DelayNotElapsed");
            await time.increase(48 * HOUR);
            await expect(token.executeValidatorChange()).to.emit(token, "ValidatorBatchAdded");
            expect(await token.validatorCount()).to.equal(6n);
            expect(await token.requiredMintSignatures()).to.equal(4n);
            await expect(token.executeValidatorChange()).to.be.revertedWithCustomError(token, "NoChangePending");
        });

        it("each new validator signs its own seat, batches are ascending, and one change is pending at a time", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            const [a, b] = wallets(2).sort(byAddress);
            const value = { add: [a.address, b.address], remove: [], vfxBlockHeight: 100n, adminNonce: await token.adminNonce() };
            const approve = await signSorted(token, vals, "ProposeValidatorChange", value);
            const ownA = await seatOf(token, a, 100n, value.adminNonce);
            const ownB = await seatOf(token, b, 100n, value.adminNonce);
            await expect(token.proposeValidatorChange(value.add, [], 100n, approve, [ownA, ownA])).to.be.revertedWithCustomError(token, "NewValidatorDidNotSign");
            await expect(token.proposeValidatorChange(value.add, [], 100n, approve, [ownA])).to.be.revertedWithCustomError(token, "OneSignaturePerNewValidator");
            const reversed = { ...value, add: [b.address, a.address] };
            await expect(token.proposeValidatorChange(reversed.add, [], 100n, await signSorted(token, vals, "ProposeValidatorChange", reversed),
                [ownB, ownA]))
                .to.be.revertedWithCustomError(token, "NotInAscendingOrder");
            await expect(token.proposeValidatorChange(value.add, [], 100n, approve.slice(0, 1), [ownA, ownB])).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            await token.proposeValidatorChange(value.add, [], 100n, approve, [ownA, ownB]);
            await expect(proposeChange(token, vals, wallets(1))).to.be.revertedWithCustomError(token, "ChangeAlreadyPending");
        });

        it("a new validator's seat signature names no other validator: it holds for any list, at its height and nonce only", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            const [a, b] = wallets(2).sort(byAddress);
            const nonce = await token.adminNonce();
            expect(await token.SEAT_SIGNATURES()).to.equal(1n);
            const ownA = await seatOf(token, a, 100n, nonce);
            // A signature over the change itself (the first V6 build's message) is not a seat signature.
            const full = { add: [a.address, b.address], remove: [], vfxBlockHeight: 100n, adminNonce: nonce };
            const overTheList = await signOne(token, a, "ProposeValidatorChange", full);
            const alone = { add: [a.address], remove: [], vfxBlockHeight: 100n, adminNonce: nonce };
            const approveAlone = await signSorted(token, vals, "ProposeValidatorChange", alone);
            await expect(token.proposeValidatorChange(alone.add, [], 100n, approveAlone, [overTheList])).to.be.revertedWithCustomError(token, "NewValidatorDidNotSign");
            // Another height, another nonce or another seat: refused.
            await expect(token.proposeValidatorChange(alone.add, [], 100n, approveAlone, [await seatOf(token, a, 101n, nonce)])).to.be.revertedWithCustomError(token, "NewValidatorDidNotSign");
            await expect(token.proposeValidatorChange(alone.add, [], 100n, approveAlone, [await seatOf(token, a, 100n, nonce + 1n)])).to.be.revertedWithCustomError(token, "NewValidatorDidNotSign");
            await expect(token.proposeValidatorChange(alone.add, [], 100n, approveAlone, [await seatOf(token, b, 100n, nonce)])).to.be.revertedWithCustomError(token, "NewValidatorDidNotSign");
            // The same seat signature serves the list with a alone and the list with both.
            const snapshot = await ethers.provider.send("evm_snapshot", []);
            await expect(token.proposeValidatorChange(alone.add, [], 100n, approveAlone, [ownA])).to.emit(token, "ValidatorChangeProposed");
            await ethers.provider.send("evm_revert", [snapshot]);
            await expect(token.proposeValidatorChange(full.add, [], 100n, await signSorted(token, vals, "ProposeValidatorChange", full),
                [ownA, await seatOf(token, b, 100n, nonce)])).to.emit(token, "ValidatorChangeProposed");
            // Once proposed the nonce moves on: the seat signature cannot be used again.
            expect(await token.adminNonce()).to.equal(nonce + 1n);
        });

        it("the blocking minority cancels a pending change; the other kinds stay pending", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            await proposeChange(token, vals, wallets(1));
            const later = await (await (await ethers.getContractFactory("vBTCb")).deploy()).getAddress();
            await token.proposeUpgrade(later, await signSorted(token, vals, "ProposeUpgrade", { implementation: later, adminNonce: await token.adminNonce() }));
            await cancelKinds(token, vals.slice(0, 2), PENDING_VALIDATOR_CHANGE);
            expect(await token.pendingChangeEta()).to.equal(0n);
            expect(await token.pendingImplementation()).to.equal(later);
            await time.increase(48 * HOUR);
            await expect(token.executeValidatorChange()).to.be.revertedWithCustomError(token, "NoChangePending");
        });

        it("of 100, the 67 others mint without a group of 33 once two that were away are back; had the two been taken off, 65 could neither mint nor add them", async function () {
            this.timeout(120_000);
            const { token, vals, user } = await loadFixture(deployFixture);
            const more = wallets(97);
            await changeNow(token, vals, more);
            const all = [...vals, ...more];
            const [others, group] = [all.slice(0, 67), all.slice(67)];
            const [first, second, ...there] = others;
            expect(await token.requiredMintSignatures()).to.equal(67n);
            await expect(mint(token, there, user.address, 1n, "away")).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            await expect(mint(token, others, user.address, 1n, "back")).to.emit(token, "MintExecuted");

            await changeNow(token, [...there, ...group.slice(0, 2)], [], [first.address, second.address].sort((a, b) => (a.toLowerCase() < b.toLowerCase() ? -1 : 1)));
            expect(await token.validatorCount()).to.equal(98n);
            expect(await token.requiredMintSignatures()).to.equal(66n);
            await expect(mint(token, there, user.address, 1n, "stuck")).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            await expect(proposeChange(token, there, [first, second])).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            // Nor can their majority take the group off: the 33 are enough to veto it.
            expect(await token.requiredVetoSignatures()).to.equal(33n);
        });

        it("a removal leaves out a validator removed meanwhile, and the list never falls below 3", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            const more = wallets(2);
            await changeNow(token, vals, more);
            expect(await token.validatorCount()).to.equal(5n);
            const five = [...vals, ...more];
            await expect(proposeChange(token, five, [], five.slice(0, 3).map((v) => v.address))).to.be.revertedWithCustomError(token, "ValidatorsBelowMinimum");
            await changeNow(token, five, [], [more[0].address]);
            expect(await token.isValidator(more[0].address)).to.equal(false);
            expect([...(await token.getValidators())]).to.have.members([...vals, more[1]].map((v) => v.address));
            expect(await token.requiredMintSignatures()).to.equal(3n);
        });

        it("replaces a validator one for one at three validators, in one change", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            const [fresh] = wallets(1);
            await changeNow(token, vals, [fresh], [vals[0].address]);
            expect(await token.validatorCount()).to.equal(3n);
            expect(await token.isValidator(vals[0].address)).to.equal(false);
            expect(await token.isValidator(fresh.address)).to.equal(true);
            // Two out and one in would leave two: refused.
            await expect(proposeChange(token, [vals[1], vals[2], fresh], wallets(1), [vals[1].address, vals[2].address])).to.be.revertedWithCustomError(token, "ValidatorsBelowMinimum");
        });

        it("a pending change lapses 14 days after it became executable, and may then be replaced", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            const first = wallets(1);
            await proposeChange(token, vals, first);
            await expect(proposeChange(token, vals, wallets(1))).to.be.revertedWithCustomError(token, "ChangeAlreadyPending");
            await time.increase(48 * HOUR + 14 * DAY + 1);
            await expect(token.executeValidatorChange()).to.be.revertedWithCustomError(token, "ProposalLapsed");
            const second = wallets(1);
            await proposeChange(token, vals, second);
            await time.increase(48 * HOUR);
            await token.executeValidatorChange();
            expect(await token.isValidator(second[0].address)).to.equal(true);
            expect(await token.isValidator(first[0].address)).to.equal(false);
        });

        it("refuses a change that would take the list past MAX_VALIDATORS before checking a signature", async function () {
            const { token } = await loadFixture(deployFixture);
            const many = ascending(Array.from({ length: 998 }, () => ethers.Wallet.createRandom().address));
            await expect(token.proposeValidatorChange(many, [], 1n, [], many.map(() => "0x"))).to.be.revertedWithCustomError(token, "TooManyValidators");
        });

        it("holds a list of 150 and mints with 2/3 of it", async function () {
            this.timeout(120_000);
            const { token, vals, user } = await loadFixture(deployFixture);
            const more = wallets(147);
            await changeNow(token, vals, more);
            const all = [...vals, ...more];
            expect(await token.validatorCount()).to.equal(150n);
            expect(await token.requiredMintSignatures()).to.equal(100n);
            await expect(mint(token, all.slice(0, 99), user.address, 1n, "big")).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            const tx = await mint(token, all.slice(0, 100), user.address, 1n, "big");
            const receipt = await tx.wait();
            expect(receipt.gasUsed < 3_000_000n, `gas ${receipt.gasUsed}`).to.equal(true);
            // Removing one of many uses the index, not a search.
            await changeNow(token, all.slice(0, 100), [], [more[50].address]);
            expect(await token.validatorCount()).to.equal(149n);
            expect(await token.getValidators()).to.not.include(more[50].address);
        });
    });

    describe("validators that went dark", function () {
        it("a majority proposes their removal; it waits the delay and the blocking minority can cancel it", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            const more = wallets(3);
            await changeNow(token, vals, more);           // 6 validators: 2/3 is 4, a majority 4, the blocking minority 3
            const six = [...vals, ...more];
            await changeNow(token, six.slice(0, 4), wallets(1)); // 7: 2/3 is 5, a majority 4, the blocking minority 3
            expect(await token.requiredMintSignatures()).to.equal(5n);
            expect(await token.requiredRemoveSignatures()).to.equal(4n);
            const dark = ascending([more[1].address, more[2].address]);
            const value = { validators: dark, vfxBlockHeight: 7n, adminNonce: await token.adminNonce() };
            await expect(token.proposeRemoval(dark, 7n, await signSorted(token, six.slice(0, 3), "ProposeRemoval", value))).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            await token.proposeRemoval(dark, 7n, await signSorted(token, six.slice(0, 4), "ProposeRemoval", value));
            await cancelKinds(token, [more[0], more[1], more[2]], PENDING_REMOVAL);
            expect(await token.pendingRemovalEta()).to.equal(0n);

            const value2 = { ...value, adminNonce: await token.adminNonce() };
            await token.proposeRemoval(dark, 7n, await signSorted(token, six.slice(0, 4), "ProposeRemoval", value2));
            await time.increase(48 * HOUR);
            await token.executeRemoval();
            expect(await token.validatorCount()).to.equal(5n);
        });
    });

    describe("upgrades", function () {
        it("an upgrade waits the delay and needs 2/3; the blocking minority cancels it", async function () {
            const { token, vals } = await loadFixture(deployFixture);
            const impl = await (await (await ethers.getContractFactory("vBTCb")).deploy()).getAddress();
            const value = { implementation: impl, adminNonce: await token.adminNonce() };
            await expect(token.proposeUpgrade(impl, await signSorted(token, vals.slice(0, 1), "ProposeUpgrade", value))).to.be.revertedWithCustomError(token, "InsufficientSignatures");
            await token.proposeUpgrade(impl, await signSorted(token, vals.slice(0, 2), "ProposeUpgrade", value));
            await expect(token.executeUpgrade()).to.be.revertedWithCustomError(token, "DelayNotElapsed");
            await cancelKinds(token, vals.slice(1, 3), PENDING_UPGRADE);
            await time.increase(48 * HOUR);
            await expect(token.executeUpgrade()).to.be.revertedWithCustomError(token, "NoUpgradePending");
        });

        it("nothing but executeUpgrade can upgrade it", async function () {
            const { token } = await loadFixture(deployFixture);
            const impl = await (await (await ethers.getContractFactory("vBTCb")).deploy()).getAddress();
            await expect(token.upgradeToAndCall(impl, "0x")).to.be.revertedWithCustomError(token, "UseProposeUpgrade");
        });

        it("the implementation contract itself approves nothing", async function () {
            const { token, vals, user } = await loadFixture(deployFixture);
            const impl = (await ethers.getContractFactory("vBTCb")).attach(await upgrades.erc1967.getImplementationAddress(await token.getAddress()));
            await expect(mint(impl, vals, user.address, 1n, "x")).to.be.reverted;
        });
    });

    describe("upgrade from the deployed V5", function () {
        async function deployV5Fixture() {
            const vals = wallets(4);
            const casters = wallets(4);
            const [, user] = await ethers.getSigners();
            const V5 = await ethers.getContractFactory("vBTCbV5");
            const token = await upgrades.deployProxy(V5, ["Verified Bitcoin on Base", "vBTC.b", vals.map((v) => v.address), casters.map((c) => c.address)], { kind: "uups" });
            const self = await token.getAddress();
            const v5Domain = await domainOf(token, "4");
            const both = [...vals.slice(0, 3), ...casters.slice(0, 3)];
            const v5Sign = (signers, type, value) => Promise.all(signers.map((w) => w.signTypedData(v5Domain, { [type]: V5_TYPES[type] }, value)));
            return { token, vals, casters, user, self, both, v5Sign };
        }

        async function upgradeToV6({ token, both, self, v5Sign }) {
            const V6 = await ethers.getContractFactory("vBTCb");
            const impl = await upgrades.prepareUpgrade(self, V6, { kind: "uups" }); // storage layout check
            await token.proposeUpgrade(impl, await v5Sign(both, "ProposeUpgrade", { implementation: impl, adminNonce: await token.adminNonce() }));
            await time.increase(48 * HOUR);
            await token.executeUpgrade();
            expect(await upgrades.erc1967.getImplementationAddress(self)).to.equal(impl);
            return V6.attach(self);
        }

        it("keeps every balance, lock, validator and nonce; the casters approve nothing from then on", async function () {
            const f = await loadFixture(deployV5Fixture);
            const { token, vals, casters, user, both, v5Sign } = f;
            const value = { to: user.address, amount: 60_000n, lockId: "lock-a", nonce: 1n };
            await token.mintWithProof(user.address, 60_000n, "lock-a", 1n, await v5Sign(both, "Mint", value));

            const v6 = await upgradeToV6(f);
            expect(await v6.balanceOf(user.address)).to.equal(60_000n);
            expect(await v6.getValidators()).to.deep.equal(vals.map((v) => v.address));
            expect(await v6.isLockIdUsed("lock-a")).to.equal(true);
            expect(await v6.requiredMintSignatures()).to.equal(3n);
            expect(await v6.upgradeDelay()).to.equal(BigInt(48 * HOUR));

            await expect(mint(v6, casters, user.address, 1n, "casters")).to.be.revertedWithCustomError(v6, "InsufficientSignatures");
            await expect(mint(v6, vals, user.address, 1n, "lock-a")).to.be.revertedWithCustomError(v6, "LockIdAlreadyUsed");
            await expect(mint(v6, vals.slice(1, 3), user.address, 1n, "short")).to.be.revertedWithCustomError(v6, "InsufficientSignatures");
            await mint(v6, vals.slice(1, 4), user.address, 5_000n, "lock-b");
            expect(await v6.balanceOf(user.address)).to.equal(65_000n);

            // A seat from before V6 has no index entry: it is found and removed all the same.
            await changeNow(v6, vals, wallets(1));
            await changeNow(v6, vals, [], [vals[0].address]);
            expect(await v6.isValidator(vals[0].address)).to.equal(false);
            expect(await v6.validatorCount()).to.equal(4n);
        });

        it("a removal pending from V5 is carried out for its validators only", async function () {
            const f = await loadFixture(deployV5Fixture);
            const { token, vals, casters, v5Sign } = f;
            const value = { validators: [vals[2].address], casters: [casters[2].address], vfxBlockHeight: 5n, adminNonce: await token.adminNonce() };
            await token.proposeRemoval(value.validators, value.casters, 5n, await v5Sign([...vals.slice(0, 3), ...casters.slice(0, 3)], "ProposeRemoval", value));
            const v6 = await upgradeToV6(f);
            await v6.executeRemoval();
            expect(await v6.isValidator(vals[2].address)).to.equal(false);
            expect(await v6.validatorCount()).to.equal(3n);
            expect(await v6.getPendingRemovals()).to.deep.equal([]);
        });

        it("a V3 proxy (Base mainnet) upgrades straight to V6 and keeps every balance and lock", async function () {
            const vals = wallets(3);
            const [, user] = await ethers.getSigners();
            const V3 = await ethers.getContractFactory("vBTCbV3");
            const token = await upgrades.deployProxy(V3, ["Verified Bitcoin on Base", "vBTC.b", vals.map((v) => v.address)], { initializer: "initialize", kind: "uups" });
            const self = await token.getAddress();
            const { chainId } = await ethers.provider.getNetwork();
            const h = ethers.solidityPackedKeccak256(["address", "uint256", "string", "uint256", "uint256", "address"], [user.address, 40_000n, "v3-lock", 1n, chainId, self]);
            await token.mintWithProof(user.address, 40_000n, "v3-lock", 1n, await Promise.all(vals.slice(0, 2).map((v) => v.signMessage(ethers.getBytes(h)))));

            const V6 = await ethers.getContractFactory("vBTCb");
            const impl = await upgrades.prepareUpgrade(self, V6, { kind: "uups" });
            const u = ethers.solidityPackedKeccak256(["string", "address", "uint256", "uint256", "address"], ["UPGRADE", impl, 0n, chainId, self]);
            await token.upgradeWithValidatorApproval(impl, await Promise.all(vals.slice(0, 2).map((v) => v.signMessage(ethers.getBytes(u)))));

            const v6 = V6.attach(self);
            expect(await v6.balanceOf(user.address)).to.equal(40_000n);
            expect(await v6.isLockIdUsed("v3-lock")).to.equal(true);
            expect(await v6.getValidators()).to.deep.equal(vals.map((v) => v.address));
            await mint(v6, vals.slice(0, 2), user.address, 1_000n, "v6-lock");
            expect(await v6.balanceOf(user.address)).to.equal(41_000n);
        });

        it("keeps every V5 slot recorded in the Base Sepolia manifest", async function () {
            const manifest = JSON.parse(fs.readFileSync(path.join(__dirname, "..", ".openzeppelin", "base-sepolia.json"), "utf8"));
            const v5 = Object.values(manifest.impls).find((i) => i.address === "0xA51a3C62a48B77fA7b8011d8aec6fb5b24F65934");
            expect(v5, "the V5 implementation behind the devnet proxy").to.not.equal(undefined);
            expectSlotsKept(v5.layout.storage, await currentLayout());
        });

        it("keeps every V3 slot recorded in the Base mainnet manifest", async function () {
            const manifest = JSON.parse(fs.readFileSync(path.join(__dirname, "..", ".openzeppelin", "base.json"), "utf8"));
            const impls = Object.values(manifest.impls);
            expect(impls.length).to.equal(1);
            expectSlotsKept(impls[0].layout.storage, await currentLayout());
        });
    });

    it("fits in a Base contract: deployed code under 24,576 bytes", async function () {
        const { deployedBytecode } = await artifacts.readArtifact("contracts/vBTCb.sol:vBTCb");
        expect((deployedBytecode.length - 2) / 2).to.be.lessThan(24_576);
    });

    it("Core's CONTRACT_ABI_V6 (BaseBridgeService.cs) is this contract's ABI", async function () {
        const src = fs.readFileSync(path.join(__dirname, "..", "..", "VerifiedXCore", "Bitcoin", "Services", "BaseBridgeService.cs"), "utf8");
        const literal = src.match(/CONTRACT_ABI_V6 = @"((?:[^"]|"")*)"/);
        expect(literal, "CONTRACT_ABI_V6 not found").to.not.equal(null);
        const core = JSON.parse(literal[1].replace(/""/g, '"'));
        const { abi } = await artifacts.readArtifact("contracts/vBTCb.sol:vBTCb");
        expect(core).to.deep.equal(abi);
    });
});

// Storage slots V5 renamed (the variable is kept, under a new name, at the same slot).
const RENAMED = { requiredRemoveSignatures: "_retiredRemoveThreshold" };

function expectSlotsKept(deployed, current) {
    const end = (s) => BigInt(s.slot) + (s.label === "__gap" ? BigInt(s.type.match(/\)(\d+)_storage/)[1]) : 1n);
    for (const d of deployed.filter((s) => s.label !== "__gap")) {
        const label = RENAMED[d.label] ?? d.label;
        const n = current.find((s) => s.label === label);
        expect(n, d.label).to.not.equal(undefined);
        expect([n.slot, n.offset], d.label).to.deep.equal([d.slot, d.offset]);
    }
    const oldGap = deployed.find((s) => s.label === "__gap");
    const newGap = current.find((s) => s.label === "__gap");
    expect(end(newGap)).to.equal(end(oldGap));
    const added = current.filter((s) => !deployed.some((d) => (RENAMED[d.label] ?? d.label) === s.label));
    for (const s of added) expect(BigInt(s.slot) < BigInt(newGap.slot), s.label).to.equal(true);
}

async function currentLayout() {
    const buildInfo = await artifacts.getBuildInfo("contracts/vBTCb.sol:vBTCb");
    return buildInfo.output.contracts["contracts/vBTCb.sol"]["vBTCb"].storageLayout.storage;
}
