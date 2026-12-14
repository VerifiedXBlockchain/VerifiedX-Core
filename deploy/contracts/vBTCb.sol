// SPDX-License-Identifier: MIT
pragma solidity ^0.8.26;

import "@openzeppelin/contracts-upgradeable/token/ERC20/ERC20Upgradeable.sol";
import "@openzeppelin/contracts-upgradeable/proxy/utils/UUPSUpgradeable.sol";
import "@openzeppelin/contracts/utils/cryptography/ECDSA.sol";
import "@openzeppelin/contracts/utils/cryptography/MessageHashUtils.sol";

/**
 * @title vBTCb - Verified Bitcoin on Base (Production)
 * @notice ERC-20 for vBTC bridged from VFX. No owner, admin or pause key: every privileged action needs 2/3 of the listed
 *         validators, and every change to the list, the code or the delay waits upgradeDelay() in public, where the
 *         validators' blocking minority can cancel it.
 * @dev Deploy behind an ERC1967 UUPS proxy. V6 upgrades a V5 (or V3) proxy in place; its storage keeps every V5 slot.
 *
 * V6 (trust model of 3 December 2026, section 7):
 * - The list is the VFX validator seats. Approvals come from the validators alone: 2/3 of the list. The caster group of
 *   V4 and V5 no longer approves anything, and its functions are gone; the slots stay, unused.
 * - The list holds up to MAX_VALIDATORS (1,000), so it can hold every seat.
 * - A mint names the VFX block it was signed at (height and hash), so a mint with no lock behind it can be judged against
 *   one point of VFX history.
 * - Every change to the list waits upgradeDelay(), like an upgrade and a delay change: proposeValidatorChange, then
 *   executeValidatorChange by anyone. The validators' blocking minority cancels any of them meanwhile.
 * - Validators that went dark (too many for 2/3 to be reached) are cleared by proposeRemoval on a majority, which also
 *   waits the delay and can be cancelled by the blocking minority.
 * - Signatures are counted in ascending signer order, so a repeated signer is found in one pass: the check is linear in
 *   the number of signatures, whatever the size of the list. Batches of addresses are ascending for the same reason.
 * - Every message is EIP-712 typed data under the domain ("vBTCb", "6", chainId, this contract): bound to this contract,
 *   this chain and, by its type, one purpose. No V5 signature is valid here.
 */
contract vBTCb is ERC20Upgradeable, UUPSUpgradeable {
    // ── Storage. Every V5 slot, in V5's order. ─────────────────────────────────────────────────────────────────────
    mapping(address => bool) public isValidator;
    address[] public validators;
    uint256 public validatorCount;
    uint256 public requiredMintSignatures;
    /// @dev V3's stored removal threshold; requiredRemoveSignatures() is computed since V5. Slot kept, never read.
    /// @custom:oz-renamed-from requiredRemoveSignatures
    uint256 private _retiredRemoveThreshold;

    uint256 public constant MIN_REQUIRED_SIGNATURES = 2;
    uint256 public constant MIN_VALIDATORS = 3;
    uint256 public constant MAX_VALIDATORS = 1_000;
    uint256 public constant DEFAULT_UPGRADE_DELAY = 48 hours;
    uint256 public constant MAX_UPGRADE_DELAY = 30 days;
    /// @notice How long after it becomes executable a pending proposal can still be executed.
    uint256 public constant PROPOSAL_GRACE_PERIOD = 14 days;
    uint256 public constant MESSAGE_VERSION = 6;
    /// @notice A new validator signs AcceptSeat, its own seat alone, rather than the change that adds it (see
    ///         proposeValidatorChange). Read by nodes to tell this build from the first V6 build.
    uint256 public constant SEAT_SIGNATURES = 1;
    /// @notice The smallest burn, to Bitcoin or to VFX: the smallest part a VFX vault pays in an exit, and the smallest lock VFX bridges.
    uint256 public constant MIN_BTC_EXIT_SATS = 25_186;
    /// @notice Bits for cancelPendingKinds.
    uint256 public constant PENDING_UPGRADE = 1;
    uint256 public constant PENDING_UPGRADE_DELAY = 2;
    uint256 public constant PENDING_REMOVAL = 4;
    uint256 public constant PENDING_VALIDATOR_CHANGE = 8;

    bytes32 private constant DOMAIN_TYPEHASH =
        keccak256("EIP712Domain(string name,string version,uint256 chainId,address verifyingContract)");
    bytes32 private constant DOMAIN_NAME_HASH = keccak256("vBTCb");
    bytes32 private constant DOMAIN_VERSION_HASH = keccak256("6");

    bytes32 private constant MINT_TYPEHASH =
        keccak256("Mint(address to,uint256 amount,string lockId,uint256 nonce,uint256 vfxHeight,bytes32 vfxBlockHash)");
    bytes32 private constant PROPOSE_VALIDATOR_CHANGE_TYPEHASH =
        keccak256("ProposeValidatorChange(address[] add,address[] remove,uint256 vfxBlockHeight,uint256 adminNonce)");
    bytes32 private constant PROPOSE_REMOVAL_TYPEHASH =
        keccak256("ProposeRemoval(address[] validators,uint256 vfxBlockHeight,uint256 adminNonce)");
    bytes32 private constant ACCEPT_SEAT_TYPEHASH =
        keccak256("AcceptSeat(address validator,uint256 vfxBlockHeight,uint256 adminNonce)");
    bytes32 private constant PROPOSE_UPGRADE_TYPEHASH =
        keccak256("ProposeUpgrade(address implementation,uint256 adminNonce)");
    bytes32 private constant PROPOSE_UPGRADE_DELAY_TYPEHASH =
        keccak256("ProposeUpgradeDelay(uint256 delay,uint256 adminNonce)");
    bytes32 private constant CANCEL_PENDING_TYPEHASH =
        keccak256("CancelPending(uint256 adminNonce)");
    bytes32 private constant CANCEL_PENDING_KINDS_TYPEHASH =
        keccak256("CancelPendingKinds(uint256 kinds,uint256 adminNonce)");
    bytes32 private constant REFUND_TYPEHASH =
        keccak256("Refund(address to,uint256 amount,string burnId)");

    error AlreadyAValidator();
    error BelowSmallestExit();
    error BurnAlreadyRefunded();
    error ChangeAlreadyPending();
    error DelayChangeAlreadyPending();
    error DelayNotElapsed();
    error DelayOutOfRange();
    error EmptyBatch();
    error InsufficientSignatures();
    error InvalidAddress();
    error InvalidBTCAddress();
    error InvalidImplementation();
    error InvalidRecipient();
    error InvalidValidatorAddress();
    error InvalidVfxBlock();
    error LockIdAlreadyUsed();
    error MinPayoutAboveAmount();
    error NeedAtLeast3Validators();
    error NewValidatorDidNotSign();
    error NoChangePending();
    error NoDelayChangePending();
    error NoRemovalPending();
    error NoUpgradePending();
    error NotAVFXAddress();
    error NotAValidator();
    error NothingPending();
    error NotInAscendingOrder();
    error OneSignaturePerNewValidator();
    error ProposalLapsed();
    error ProposedBeforeV5();
    error RemovalAlreadyPending();
    error TooManyValidators();
    error UnknownKinds();
    error UpgradeAlreadyPending();
    error UseProposeUpgrade();
    error VFXDestinationRequired();
    error ValidatorsBelowMinimum();
    error ZeroAmount();

    mapping(bytes32 => bool) public usedLockIds;
    uint256 public adminNonce;

    event MintExecuted(address indexed to, uint256 amount, string lockId, uint256 nonce);
    /// @notice The VFX block a mint was signed at (V6).
    event MintVfxBlock(string lockId, uint256 vfxHeight, bytes32 vfxBlockHash);
    event VfxExitBurned(address indexed burner, uint256 amount, string vfxDestinationAddress, uint256 chainId);
    event BTCExitBurned(address indexed burner, uint256 amount, string btcDestination, uint256 chainId);
    event ValidatorBatchAdded(address[] validators, uint256 vfxBlockHeight);
    event ValidatorBatchRemoved(address[] validators, uint256 vfxBlockHeight);
    event ValidatorChangeProposed(address[] added, address[] removed, uint256 vfxBlockHeight, uint256 eta, uint256 adminNonce);
    event ContractUpgraded(address indexed newImplementation, uint256 adminNonce);
    event UpgradeProposed(address indexed newImplementation, uint256 eta, uint256 adminNonce);
    event UpgradeDelayProposed(uint256 newDelay, uint256 eta, uint256 adminNonce);
    event UpgradeDelayChanged(uint256 newDelay);
    event RemovalProposed(address[] validators, uint256 vfxBlockHeight, uint256 eta, uint256 adminNonce);
    event PendingCancelled(uint256 kinds, uint256 adminNonce);
    event BTCExitMinPayout(address indexed burner, uint256 minPayoutSats);
    event BurnRefunded(address indexed to, uint256 amount, string burnId);

    /// @dev Set only inside executeUpgrade, for the one upgrade it carries out.
    bool private _upgradeAuthorized;

    address public pendingImplementation;
    uint256 public pendingUpgradeEta;
    uint256 private _upgradeDelay;
    uint256 public pendingUpgradeDelay;
    uint256 public pendingUpgradeDelayEta;
    address[] private _pendingRemovals;
    uint256 public pendingRemovalHeight;
    uint256 public pendingRemovalEta;
    /// @dev V4/V5's caster list. No caster approves anything from V6; kept for the storage layout.
    mapping(address => bool) internal isCaster;
    address[] private _casters;
    address[] private _pendingCasterRemovals;
    /// @notice The admin nonce a validator was seated at: a pending removal or change leaves out one seated after it was proposed.
    mapping(address => uint256) public validatorSince;
    /// @dev V5's caster seat nonces; unused from V6.
    mapping(address => uint256) internal casterSince;
    /// @notice The admin nonce of the pending removal (0: proposed before V5, never executed).
    uint256 public pendingRemovalNonce;
    /// @notice Burns already minted back by refundBurn.
    mapping(bytes32 => bool) public refundedBurns;
    /// @dev V5's pending caster additions; unused from V6.
    address[] private _pendingCasterAdds;

    // ── V6 storage ─────────────────────────────────────────────────────────────────────────────────────────────────
    address[] private _pendingAdds;
    address[] private _pendingRemoves;
    uint256 public pendingChangeHeight;
    uint256 public pendingChangeEta;
    /// @notice The admin nonce the pending change was proposed at, plus one (0: none).
    uint256 public pendingChangeNonce;
    /// @dev 1 + a validator's index in `validators`, kept from V6 (0 for a seat from before it: then it is searched for).
    mapping(address => uint256) private _validatorIndex;

    /// @custom:oz-upgrades-unsafe-allow constructor
    constructor() {
        _disableInitializers();
    }

    /// @notice A new proxy (a fresh network). An existing V5 or V3 proxy is upgraded in place and never initialized again.
    function initialize(string memory name_, string memory symbol_, address[] memory initialValidators) public initializer {
        __ERC20_init(name_, symbol_);
        require(initialValidators.length >= MIN_VALIDATORS, NeedAtLeast3Validators());
        require(initialValidators.length <= MAX_VALIDATORS, TooManyValidators());
        for (uint256 i = 0; i < initialValidators.length; i++) {
            address v = initialValidators[i];
            require(v != address(0), InvalidValidatorAddress());
            require(!isValidator[v], AlreadyAValidator());
            _seat(v);
        }
        validatorCount = initialValidators.length;
        _recalculateThresholds();
    }

    function decimals() public pure override returns (uint8) {
        return 8;
    }

    // ── Mint, burns, refunds ───────────────────────────────────────────────────────────────────────────────────────

    /**
     * @notice Mints against a VFX bridge lock, once per lock, with 2/3 of the validators.
     * @param vfxHeight the VFX block the signers judged the lock at; with vfxBlockHash, the point of VFX history a mint
     *        with no lock behind it is judged against.
     * @param signatures in ascending order of their signers' addresses (others are skipped).
     */
    function mintWithProof(
        address to,
        uint256 amount,
        string calldata lockId,
        uint256 nonce,
        uint256 vfxHeight,
        bytes32 vfxBlockHash,
        bytes[] calldata signatures
    ) external onlyProxy {
        require(to != address(0), InvalidRecipient());
        require(amount > 0, ZeroAmount());
        require(vfxHeight > 0 && vfxBlockHash != bytes32(0), InvalidVfxBlock());

        bytes32 lockIdHash = keccak256(bytes(lockId));
        require(!usedLockIds[lockIdHash], LockIdAlreadyUsed());

        bytes32 digest = _hashTypedData(keccak256(abi.encode(MINT_TYPEHASH, to, amount, lockIdHash, nonce, vfxHeight, vfxBlockHash)));
        _requireApproval(digest, signatures);

        usedLockIds[lockIdHash] = true;
        _mint(to, amount);

        emit MintExecuted(to, amount, lockId, nonce);
        emit MintVfxBlock(lockId, vfxHeight, vfxBlockHash);
    }

    /// @notice Burns vBTC.b to exit to a VFX address of this network (see _isVfxAddress).
    function burnForVfxExit(uint256 amount, string calldata vfxDestinationAddress) external onlyProxy {
        require(amount >= MIN_BTC_EXIT_SATS, BelowSmallestExit());
        require(bytes(vfxDestinationAddress).length > 0, VFXDestinationRequired());
        require(_isVfxAddress(vfxDestinationAddress), NotAVFXAddress());
        _burn(msg.sender, amount);
        emit VfxExitBurned(msg.sender, amount, vfxDestinationAddress, block.chainid);
    }

    /// @notice Burns vBTC.b to exit to a Bitcoin address. Bitcoin fees come out of the amount.
    function burnForBTCExit(uint256 amount, string calldata btcDestination) external onlyProxy {
        _burnForBTCExit(amount, btcDestination);
    }

    /// @notice burnForBTCExit with the least the holder accepts after Bitcoin fees; VFX refunds an exit it cannot pay at it.
    function burnForBTCExitWithMinPayout(uint256 amount, string calldata btcDestination, uint256 minPayoutSats) external onlyProxy {
        require(minPayoutSats <= amount, MinPayoutAboveAmount());
        _burnForBTCExit(amount, btcDestination);
        emit BTCExitMinPayout(msg.sender, minPayoutSats);
    }

    function _burnForBTCExit(uint256 amount, string calldata btcDestination) internal {
        require(amount >= MIN_BTC_EXIT_SATS, BelowSmallestExit());
        require(bytes(btcDestination).length >= 26, InvalidBTCAddress());
        _burn(msg.sender, amount);
        emit BTCExitBurned(msg.sender, amount, btcDestination, block.chainid);
    }

    /// @notice Mints back, once per burn, a burn VFX recorded it cannot pay, with 2/3 of the validators.
    function refundBurn(address to, uint256 amount, string calldata burnId, bytes[] calldata signatures) external onlyProxy {
        require(to != address(0), InvalidRecipient());
        require(amount > 0, ZeroAmount());
        bytes32 burnIdHash = keccak256(bytes(burnId));
        require(!refundedBurns[burnIdHash], BurnAlreadyRefunded());

        bytes32 digest = _hashTypedData(keccak256(abi.encode(REFUND_TYPEHASH, to, amount, burnIdHash)));
        _requireApproval(digest, signatures);

        refundedBurns[burnIdHash] = true;
        _mint(to, amount);
        emit BurnRefunded(to, amount, burnId);
    }

    function isBurnRefunded(string calldata burnId) external view returns (bool) {
        return refundedBurns[keccak256(bytes(burnId))];
    }

    // ── The validator list ─────────────────────────────────────────────────────────────────────────────────────────

    /**
     * @notice Proposes one change to the list: validators to add and validators to remove, each in ascending address
     *         order. Needs 2/3 of the validators, and each new validator signs AcceptSeat for its own seat at the same
     *         VFX height and admin nonce, so no seat goes to an address whose key nobody holds. A seat signature names no
     *         other validator, so it holds whichever of the others the change adds. It waits upgradeDelay(); anyone
     *         executes it then.
     * @param newValidatorSignatures one per added validator, in the same order.
     */
    function proposeValidatorChange(
        address[] calldata add,
        address[] calldata remove,
        uint256 vfxBlockHeight,
        bytes[] calldata signatures,
        bytes[] calldata newValidatorSignatures
    ) external onlyProxy {
        require(add.length + remove.length > 0, EmptyBatch());
        require(newValidatorSignatures.length == add.length, OneSignaturePerNewValidator());
        require(pendingChangeEta == 0 || _lapsed(pendingChangeEta), ChangeAlreadyPending());
        // The list after the change, additions counted: a replacement at three validators is one change.
        require(remove.length <= validatorCount && validatorCount - remove.length + add.length >= MIN_VALIDATORS, ValidatorsBelowMinimum());
        require(validatorCount - remove.length + add.length <= MAX_VALIDATORS, TooManyValidators());

        bytes32 digest = _hashTypedData(keccak256(abi.encode(
            PROPOSE_VALIDATOR_CHANGE_TYPEHASH, keccak256(abi.encodePacked(add)), keccak256(abi.encodePacked(remove)),
            vfxBlockHeight, adminNonce)));
        _requireApproval(digest, signatures);

        address last = address(0);
        for (uint256 i = 0; i < add.length; i++) {
            require(add[i] > last, NotInAscendingOrder()); // also rejects address(0) and a repeat
            last = add[i];
            require(!isValidator[add[i]], AlreadyAValidator());
            bytes32 seat = _hashTypedData(keccak256(abi.encode(ACCEPT_SEAT_TYPEHASH, add[i], vfxBlockHeight, adminNonce)));
            (address own, ECDSA.RecoverError error, ) = ECDSA.tryRecover(seat, newValidatorSignatures[i]);
            require(error == ECDSA.RecoverError.NoError && own == add[i], NewValidatorDidNotSign());
        }
        last = address(0);
        for (uint256 i = 0; i < remove.length; i++) {
            require(remove[i] > last, NotInAscendingOrder());
            last = remove[i];
            require(isValidator[remove[i]], NotAValidator());
        }

        _pendingAdds = add;
        _pendingRemoves = remove;
        pendingChangeHeight = vfxBlockHeight;
        pendingChangeEta = block.timestamp + upgradeDelay();
        pendingChangeNonce = adminNonce + 1;
        emit ValidatorChangeProposed(add, remove, vfxBlockHeight, pendingChangeEta, adminNonce);
        adminNonce++;
    }

    /// @notice Anyone carries out the pending change once its delay has passed. A validator removed meanwhile, or seated
    ///         again after the proposal, is left as it is; so is an addition seated meanwhile.
    function executeValidatorChange() external onlyProxy {
        require(pendingChangeEta != 0, NoChangePending());
        require(block.timestamp >= pendingChangeEta, DelayNotElapsed());
        require(!_lapsed(pendingChangeEta), ProposalLapsed());

        uint256 nonce = pendingChangeNonce;
        address[] memory removes = _stillSeated(_pendingRemoves, nonce);
        address[] memory adds = _pendingAdds;
        uint256 height = pendingChangeHeight;
        _clearPendingChange();

        uint256 k = 0;
        for (uint256 i = 0; i < adds.length; i++) if (!isValidator[adds[i]]) adds[k++] = adds[i];
        assembly ("memory-safe") { mstore(adds, k) }

        require(validatorCount - removes.length + adds.length >= MIN_VALIDATORS, ValidatorsBelowMinimum());
        require(validatorCount - removes.length + adds.length <= MAX_VALIDATORS, TooManyValidators());
        if (removes.length > 0) _removeValidators(removes, height);
        if (adds.length > 0) {
            for (uint256 i = 0; i < adds.length; i++) {
                _seat(adds[i]);
                validatorSince[adds[i]] = adminNonce + 1;
            }
            validatorCount += adds.length;
            _recalculateThresholds();
            emit ValidatorBatchAdded(adds, height);
        }
        adminNonce++;
    }

    function getPendingValidatorChange() external view returns (address[] memory added, address[] memory removed) {
        return (_pendingAdds, _pendingRemoves);
    }

    /**
     * @notice Clears validators that went dark, when too many have for 2/3 to be reached: a majority of the validators,
     *         addresses in ascending order. It waits upgradeDelay(), and the blocking minority (the validators who could
     *         refuse a mint) can cancel it meanwhile, so a majority cannot use it to push out validators who are watching.
     */
    function proposeRemoval(address[] calldata oldValidators, uint256 vfxBlockHeight, bytes[] calldata signatures) external onlyProxy {
        require(oldValidators.length > 0, EmptyBatch());
        require(oldValidators.length <= validatorCount && validatorCount - oldValidators.length >= MIN_VALIDATORS,
            ValidatorsBelowMinimum());
        require(pendingRemovalEta == 0 || _lapsed(pendingRemovalEta) || pendingRemovalNonce == 0, RemovalAlreadyPending());

        bytes32 digest = _hashTypedData(keccak256(abi.encode(
            PROPOSE_REMOVAL_TYPEHASH, keccak256(abi.encodePacked(oldValidators)), vfxBlockHeight, adminNonce)));
        require(_countSigners(digest, signatures, _validatorMajority()) >= _validatorMajority(), InsufficientSignatures());

        address last = address(0);
        for (uint256 i = 0; i < oldValidators.length; i++) {
            require(oldValidators[i] > last, NotInAscendingOrder());
            last = oldValidators[i];
            require(isValidator[oldValidators[i]], NotAValidator());
        }

        _pendingRemovals = oldValidators;
        delete _pendingCasterRemovals;
        delete _pendingCasterAdds;
        pendingRemovalHeight = vfxBlockHeight;
        pendingRemovalEta = block.timestamp + upgradeDelay();
        pendingRemovalNonce = adminNonce + 1;
        emit RemovalProposed(oldValidators, vfxBlockHeight, pendingRemovalEta, adminNonce);
        adminNonce++;
    }

    /// @notice Anyone carries out a proposed removal once its delay has passed. A validator seated again after the proposal
    ///         is left out of it. A removal proposed before V5 is not carried out: propose it again.
    function executeRemoval() external onlyProxy {
        require(pendingRemovalEta != 0, NoRemovalPending());
        require(pendingRemovalNonce != 0, ProposedBeforeV5());
        require(block.timestamp >= pendingRemovalEta, DelayNotElapsed());
        require(!_lapsed(pendingRemovalEta), ProposalLapsed());

        address[] memory list = _stillSeated(_pendingRemovals, pendingRemovalNonce);
        uint256 height = pendingRemovalHeight;
        _clearPendingRemoval();

        require(validatorCount - list.length >= MIN_VALIDATORS, ValidatorsBelowMinimum());
        if (list.length > 0) {
            _removeValidators(list, height);
            adminNonce++;
        }
    }

    function getPendingRemovals() external view returns (address[] memory) {
        return _pendingRemovals;
    }

    // ── Upgrades and the delay ─────────────────────────────────────────────────────────────────────────────────────

    /// @notice How long a proposed change, upgrade, delay change or removal waits before it can be executed.
    function upgradeDelay() public view returns (uint256) {
        return _upgradeDelay == 0 ? DEFAULT_UPGRADE_DELAY : _upgradeDelay;
    }

    function proposeUpgrade(address newImplementation, bytes[] calldata signatures) external onlyProxy {
        require(newImplementation.code.length > 0, InvalidImplementation());
        require(pendingImplementation == address(0) || _lapsed(pendingUpgradeEta), UpgradeAlreadyPending());

        bytes32 digest = _hashTypedData(keccak256(abi.encode(PROPOSE_UPGRADE_TYPEHASH, newImplementation, adminNonce)));
        _requireApproval(digest, signatures);

        pendingImplementation = newImplementation;
        pendingUpgradeEta = block.timestamp + upgradeDelay();
        emit UpgradeProposed(newImplementation, pendingUpgradeEta, adminNonce);
        adminNonce++;
    }

    /// @notice Anyone may execute a proposed upgrade once its delay has passed. No call data is passed to it.
    function executeUpgrade() external onlyProxy {
        address impl = pendingImplementation;
        require(impl != address(0), NoUpgradePending());
        require(block.timestamp >= pendingUpgradeEta, DelayNotElapsed());
        require(!_lapsed(pendingUpgradeEta), ProposalLapsed());

        pendingImplementation = address(0);
        pendingUpgradeEta = 0;
        _upgradeAuthorized = true;
        upgradeToAndCall(impl, new bytes(0));
        emit ContractUpgraded(impl, adminNonce);
    }

    function proposeUpgradeDelay(uint256 newDelay, bytes[] calldata signatures) external onlyProxy {
        require(newDelay >= DEFAULT_UPGRADE_DELAY && newDelay <= MAX_UPGRADE_DELAY, DelayOutOfRange());
        require(pendingUpgradeDelayEta == 0 || _lapsed(pendingUpgradeDelayEta), DelayChangeAlreadyPending());

        bytes32 digest = _hashTypedData(keccak256(abi.encode(PROPOSE_UPGRADE_DELAY_TYPEHASH, newDelay, adminNonce)));
        _requireApproval(digest, signatures);

        pendingUpgradeDelay = newDelay;
        pendingUpgradeDelayEta = block.timestamp + upgradeDelay();
        emit UpgradeDelayProposed(newDelay, pendingUpgradeDelayEta, adminNonce);
        adminNonce++;
    }

    function executeUpgradeDelay() external onlyProxy {
        require(pendingUpgradeDelayEta != 0, NoDelayChangePending());
        require(block.timestamp >= pendingUpgradeDelayEta, DelayNotElapsed());
        require(!_lapsed(pendingUpgradeDelayEta), ProposalLapsed());

        _upgradeDelay = pendingUpgradeDelay;
        pendingUpgradeDelay = 0;
        pendingUpgradeDelayEta = 0;
        emit UpgradeDelayChanged(_upgradeDelay);
    }

    // ── Cancelling ─────────────────────────────────────────────────────────────────────────────────────────────────

    /// @notice The blocking minority drops everything pending: a change, an upgrade, a delay change and a removal.
    function cancelPending(bytes[] calldata signatures) external onlyProxy {
        uint256 all = PENDING_UPGRADE | PENDING_UPGRADE_DELAY | PENDING_REMOVAL | PENDING_VALIDATOR_CHANGE;
        require(_pendingKinds() != 0, NothingPending());
        _requireVeto(_hashTypedData(keccak256(abi.encode(CANCEL_PENDING_TYPEHASH, adminNonce))), signatures);
        _cancel(all);
    }

    /// @notice The blocking minority drops the pending kinds it names (bits PENDING_*), and leaves the others pending.
    function cancelPendingKinds(uint256 kinds, bytes[] calldata signatures) external onlyProxy {
        require(kinds != 0 && kinds <= (PENDING_UPGRADE | PENDING_UPGRADE_DELAY | PENDING_REMOVAL | PENDING_VALIDATOR_CHANGE), UnknownKinds());
        require(kinds & _pendingKinds() != 0, NothingPending());
        _requireVeto(_hashTypedData(keccak256(abi.encode(CANCEL_PENDING_KINDS_TYPEHASH, kinds, adminNonce))), signatures);
        _cancel(kinds);
    }

    function _pendingKinds() internal view returns (uint256 kinds) {
        if (pendingImplementation != address(0)) kinds |= PENDING_UPGRADE;
        if (pendingUpgradeDelayEta != 0) kinds |= PENDING_UPGRADE_DELAY;
        if (pendingRemovalEta != 0) kinds |= PENDING_REMOVAL;
        if (pendingChangeEta != 0) kinds |= PENDING_VALIDATOR_CHANGE;
    }

    function _cancel(uint256 kinds) internal {
        emit PendingCancelled(kinds & _pendingKinds(), adminNonce);
        if (kinds & PENDING_UPGRADE != 0) {
            pendingImplementation = address(0);
            pendingUpgradeEta = 0;
        }
        if (kinds & PENDING_UPGRADE_DELAY != 0) {
            pendingUpgradeDelay = 0;
            pendingUpgradeDelayEta = 0;
        }
        if (kinds & PENDING_REMOVAL != 0) _clearPendingRemoval();
        if (kinds & PENDING_VALIDATOR_CHANGE != 0) _clearPendingChange();
        adminNonce++;
    }

    // ── Views ──────────────────────────────────────────────────────────────────────────────────────────────────────

    function getValidators() external view returns (address[] memory) {
        return validators;
    }

    function getAdminNonce() external view returns (uint256) {
        return adminNonce;
    }

    function isLockIdUsed(string calldata lockId) external view returns (bool) {
        return usedLockIds[keccak256(abi.encodePacked(lockId))];
    }

    /// @notice A strict majority of the validators: what proposeRemoval needs.
    function requiredRemoveSignatures() public view returns (uint256) {
        return _validatorMajority();
    }

    /// @notice The validators who could refuse a mint: validatorCount - requiredMintSignatures + 1. They cancel what is pending.
    function requiredVetoSignatures() public view returns (uint256) {
        return validatorCount - requiredMintSignatures + 1;
    }

    /// @notice EIP-712 domain separator for this contract on this chain.
    function DOMAIN_SEPARATOR() public view returns (bytes32) {
        return keccak256(abi.encode(DOMAIN_TYPEHASH, DOMAIN_NAME_HASH, DOMAIN_VERSION_HASH, block.chainid, address(this)));
    }

    // ── Internals ──────────────────────────────────────────────────────────────────────────────────────────────────

    function _hashTypedData(bytes32 structHash) internal view returns (bytes32) {
        return MessageHashUtils.toTypedDataHash(DOMAIN_SEPARATOR(), structHash);
    }

    function _recalculateThresholds() internal {
        requiredMintSignatures = _max(MIN_REQUIRED_SIGNATURES, (validatorCount * 2 + 2) / 3);
    }

    function _validatorMajority() internal view returns (uint256) {
        return _max(MIN_REQUIRED_SIGNATURES, validatorCount / 2 + 1);
    }

    function _requireApproval(bytes32 digest, bytes[] calldata signatures) internal view {
        require(_countSigners(digest, signatures, requiredMintSignatures) >= requiredMintSignatures, InsufficientSignatures());
    }

    function _requireVeto(bytes32 digest, bytes[] calldata signatures) internal view {
        uint256 need = requiredVetoSignatures();
        require(_countSigners(digest, signatures, need) >= need, InsufficientSignatures());
    }

    /**
     * @dev Distinct current validators that signed `digest`, counted in one pass: a signature counts only when its signer is
     *      a validator and its address is above the last one counted, so a repeat is never counted twice. Malformed
     *      signatures, other signers and signers out of order are skipped. Stops once `need` is reached. Counts nothing
     *      while the contract holds fewer than MIN_VALIDATORS validators (the implementation itself holds none).
     */
    function _countSigners(bytes32 digest, bytes[] calldata signatures, uint256 need) internal view returns (uint256 v) {
        if (validatorCount < MIN_VALIDATORS) return 0;
        address last = address(0);
        for (uint256 i = 0; i < signatures.length && v < need; i++) {
            (address recovered, ECDSA.RecoverError error, ) = ECDSA.tryRecover(digest, signatures[i]);
            if (error != ECDSA.RecoverError.NoError || recovered <= last || !isValidator[recovered]) continue;
            last = recovered;
            v++;
        }
    }

    function _seat(address v) internal {
        isValidator[v] = true;
        validators.push(v);
        _validatorIndex[v] = validators.length;
    }

    /// @dev The position of a seated validator in `validators`: its index entry, or a search for a seat from before V6.
    function _positionOf(address v) internal view returns (uint256) {
        uint256 i = _validatorIndex[v];
        if (i != 0 && i <= validators.length && validators[i - 1] == v) return i - 1;
        for (uint256 j = 0; j < validators.length; j++) if (validators[j] == v) return j;
        revert NotAValidator();
    }

    function _removeValidators(address[] memory oldValidators, uint256 vfxBlockHeight) internal {
        for (uint256 i = 0; i < oldValidators.length; i++) {
            address v = oldValidators[i];
            require(isValidator[v], NotAValidator());
            uint256 at = _positionOf(v);
            address moved = validators[validators.length - 1];
            validators[at] = moved;
            _validatorIndex[moved] = at + 1;
            validators.pop();
            isValidator[v] = false;
            _validatorIndex[v] = 0;
        }
        validatorCount -= oldValidators.length;
        _recalculateThresholds();
        emit ValidatorBatchRemoved(oldValidators, vfxBlockHeight);
    }

    /// @dev The members of `pending` still seated and not seated again at or after `nonce`.
    function _stillSeated(address[] storage pending, uint256 nonce) internal view returns (address[] memory kept) {
        kept = new address[](pending.length);
        uint256 n = 0;
        for (uint256 i = 0; i < pending.length; i++) {
            address a = pending[i];
            if (isValidator[a] && validatorSince[a] < nonce) kept[n++] = a;
        }
        assembly ("memory-safe") { mstore(kept, n) }
    }

    function _clearPendingRemoval() internal {
        delete _pendingRemovals;
        delete _pendingCasterRemovals;
        delete _pendingCasterAdds;
        pendingRemovalHeight = 0;
        pendingRemovalEta = 0;
        pendingRemovalNonce = 0;
    }

    function _clearPendingChange() internal {
        delete _pendingAdds;
        delete _pendingRemoves;
        pendingChangeHeight = 0;
        pendingChangeEta = 0;
        pendingChangeNonce = 0;
    }

    function _lapsed(uint256 eta) internal view returns (bool) {
        return block.timestamp > eta + PROPOSAL_GRACE_PERIOD;
    }

    /// @dev The VFX address version byte this deployment bridges: 0x3C ('R') on Base mainnet, 0x89 ('x') elsewhere.
    function _vfxAddressVersion() internal view returns (uint256) {
        return _chainId() == 8453 ? 0x3C : 0x89;
    }

    /// @dev The chain this deployment runs on; a test harness answers for another chain.
    function _chainId() internal view virtual returns (uint256) {
        return block.chainid;
    }

    /// @dev A transparent VFX address as VFX nodes accept one: Base58Check of a version byte (this network's, or 0x89 for
    ///      a reserve address, "xRBX..." on every network), a 20-byte hash and a four-byte double-SHA-256 check.
    function _isVfxAddress(string calldata addr) internal view returns (bool) {
        bytes calldata s = bytes(addr);
        if (s.length < 26 || s.length > 35 || s[0] == "1") return false;
        uint256 value = 0;
        for (uint256 i = 0; i < s.length; i++) {
            uint256 digit = _base58Digit(s[i]);
            if (digit >= 58) return false;
            value = value * 58 + digit; // 58^35 < 2^206: no overflow
        }
        if (value >> 200 != 0) return false;
        uint256 version = value >> 192;
        bool reserve = version == 0x89 && s[0] == "x" && s[1] == "R" && s[2] == "B" && s[3] == "X";
        if (version != _vfxAddressVersion() && !reserve) return false;
        bytes21 payload = bytes21(uint168(value >> 32));
        bytes32 check = sha256(abi.encodePacked(sha256(abi.encodePacked(payload))));
        return uint32(value) == uint32(bytes4(check));
    }

    function _base58Digit(bytes1 c) internal pure returns (uint256) {
        uint8 b = uint8(c);
        if (b >= 0x31 && b <= 0x39) return b - 0x31;
        if (b >= 0x41 && b <= 0x48) return b - 0x41 + 9;
        if (b >= 0x4A && b <= 0x4E) return b - 0x4A + 17;
        if (b >= 0x50 && b <= 0x5A) return b - 0x50 + 22;
        if (b >= 0x61 && b <= 0x6B) return b - 0x61 + 33;
        if (b >= 0x6D && b <= 0x7A) return b - 0x6D + 44;
        return 58;
    }

    function _max(uint256 a, uint256 b) internal pure returns (uint256) {
        return a >= b ? a : b;
    }

    /**
     * @dev Reserved storage slots for future upgrades. V4 took ten, V5 five, V6 six (two arrays, three words, a mapping).
     */
    uint256[29] private __gap;

    function _authorizeUpgrade(address newImplementation) internal override {
        newImplementation;
        require(_upgradeAuthorized, UseProposeUpgrade());
        _upgradeAuthorized = false;
    }
}
