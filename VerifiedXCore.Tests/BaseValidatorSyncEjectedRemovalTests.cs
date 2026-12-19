using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.SlashBurnHeight, on the V6 contract (Globals.BaseBridgeV6Height): a validator signs the contract's
    /// proposeRemoval by itself when every validator it names is ejected on this node's chain by a block at least 30 deep and
    /// below a block with a valid V2 certificate; the Base validator sync proposes that removal as soon as it is, and carries
    /// it out once due; the veto loop leaves a removal of an ejected seat alone. Node-local: no block's validity changes.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseValidatorSyncEjectedRemovalTests : IDisposable
    {
        private const long Gate = 100;          // SlashBurnHeight
        private const long Slash = 150;         // the block whose evidence ejects
        private const int Nonce = 7;
        private const string Contract = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";

        private sealed record V(PrivateKey Key, string Pub, string Address, string Base);

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (string, Block, bool, bool, bool) _priorNode = (Globals.ValidatorAddress, Globals.LastBlock, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers);
        private readonly (long, long, long, long, long, long) _priorHeights = (Globals.SlashBurnHeight, Globals.BaseBridgeV6Height, Globals.SeatPopulationHeight,
            Globals.SeatChangePointBlocks, Globals.SeatRolesHeight, Globals.SeatSignOfLifeBlocks);
        private readonly (string, int) _priorContract = (BaseBridgeService.ContractAddress, BaseBridgeService.BaseChainId);
        private readonly System.Net.Http.IHttpClientFactory? _priorFactory = Globals.HttpClientFactory;
        private readonly Func<Block, bool> _priorCertified = BaseSignerSetPolicy.HasValidV2Certificate;
        private readonly Func<DateTime> _priorClock = BaseValidatorSyncService.Clock;
        private readonly long _priorSigningRecord = Globals.SigningRecordBlocks;

        private readonly List<V> _v = Enumerable.Range(0, 5).Select(_ => NewKey()).ToList();
        private readonly HashSet<long> _certified = new();
        private readonly List<(string Function, object[] Args)> _sent = new();
        private BaseBridgeService.PendingRemoval _pending = new(Array.Empty<string>(), Array.Empty<string>(), 0);
        private BaseValidatorSyncService.PendingChangeV6 _change = new(Array.Empty<string>(), Array.Empty<string>(), 0);
        private string[] _onContract;
        /// <summary>Base's newest block: each read of the contract and each transaction sent moves it on by one.</summary>
        private long _baseHead = 5_000_000;
        /// <summary>How many blocks the providers' finalized block trails Base's newest (0: what lands is final at once).</summary>
        private long _finalityLag;
        /// <summary>Whether a transaction sent here has a receipt that says which block it landed in.</summary>
        private bool _receiptBlockKnown = true;

        public BaseValidatorSyncEjectedRemovalTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"ejectedremoval_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();

            Globals.SlashBurnHeight = Gate;
            Globals.BaseBridgeV6Height = 1;
            Globals.SeatPopulationHeight = 1;
            Globals.SeatChangePointBlocks = 100_000;          // one set, taken at block 1, for every height here
            Globals.SeatRolesHeight = 1;
            Globals.SeatSignOfLifeBlocks = 1_000;
            BaseBridgeService.ContractAddress = Contract;
            BaseBridgeService.BaseChainId = 8453;

            foreach (var v in _v)
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
            for (var h = 0L; h <= 400; h++)
                BlockchainData.GetBlocks().InsertSafe(h == 10
                    ? new Block
                    {
                        Height = h, Hash = $"reg-{Guid.NewGuid():N}",
                        Transactions = _v.Select((v, i) => new Transaction
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rg" + i,
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = IpOf(i), FrostPublicKey = v.Pub, IsS3C = false }),
                        }).ToList(),
                    }
                    : new Block { Height = h, Hash = $"b{h}-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
            foreach (var v in _v)
                Bonds().Upsert(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 10, FundedSinceHeight = 10 });
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = 1, Members = _v.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = _v.Count,
            });

            _onContract = _v.Select(v => v.Base).ToArray();
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(_onContract, VbtcbTypedData.MessageVersionV6, 4, Nonce));
            BaseBridgeService.ReadPendingRemovalForTests = () =>
            {
                var finalized = System.Threading.Interlocked.Increment(ref _baseHead) - _finalityLag;
                return Task.FromResult<BaseBridgeService.PendingRemoval?>(_pending with { ReadAtBaseBlocks = (finalized, finalized) });
            };
            BaseValidatorSyncService.SubmitForTests = (f, args) => { lock (_sent) _sent.Add((f, args)); return Task.FromResult<string?>("0xtx"); };
            BaseValidatorSyncService.SubmittedBlockForTests = _ => _receiptBlockKnown ? System.Threading.Interlocked.Increment(ref _baseHead) : null;
            BaseValidatorSyncService.PendingChangeEtaForTests = () => Task.FromResult<System.Numerics.BigInteger?>(0);
            BaseValidatorSyncService.PendingChangeForTests = () => Task.FromResult<BaseValidatorSyncService.PendingChangeV6?>(_change);
            BaseSignerSetPolicy.HasValidV2Certificate = b => _certified.Contains(b.Height);
            BaseSignerSetPolicy.ForgetCertifiedAbove();
            BaseSignerSetPolicy.ForgetEjections();
            BaseValidatorSyncService.ForgetEjectedAttempts();
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            Globals.ValidatorAddress = _v[0].Address;
            At(Slash);
            VBTCValidatorRegistry.InvalidateCache();
            BaseValidatorSyncService.ForgetLeftOutAnswers();
        }

        public void Dispose()
        {
            System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
            BaseBridgeService.ReadSignerViewForTests = null;
            BaseBridgeService.ReadPendingRemovalForTests = null;
            BaseValidatorSyncService.SubmitForTests = null;
            BaseValidatorSyncService.SubmittedBlockForTests = null;
            BaseValidatorSyncService.PendingChangeEtaForTests = null;
            BaseValidatorSyncService.PendingChangeForTests = null;
            BaseValidatorSyncService.SignerViewCache = null;
            BaseValidatorSyncService.PendingCache = null;
            BaseValidatorSyncService.PendingChangeCache = null;
            BaseValidatorSyncService.ForgetLeftOutAnswers();
            BaseValidatorSyncService.ForgetEjectedAttempts();
            BaseValidatorSyncService.Clock = _priorClock;
            BaseSignerSetPolicy.HasValidV2Certificate = _priorCertified;
            BaseSignerSetPolicy.ForgetCertifiedAbove();
            BaseSignerSetPolicy.ForgetEjections();
            Globals.HttpClientFactory = _priorFactory;
            (BaseBridgeService.ContractAddress, BaseBridgeService.BaseChainId) = _priorContract;
            (Globals.SlashBurnHeight, Globals.BaseBridgeV6Height, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatRolesHeight, Globals.SeatSignOfLifeBlocks) = _priorHeights;
            (Globals.ValidatorAddress, Globals.LastBlock, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers) = _priorNode;
            Globals.SigningRecordBlocks = _priorSigningRecord;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static V NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new V(key, pub, AccountData.GetHumanAddress(pub), ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(pub).ToLowerInvariant());
        }

        private static string IpOf(int i) => $"10.0.9.{i + 1}";

        private static LiteDB.ILiteCollection<ValidatorBondRow> Bonds() => DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);

        /// <summary>This node's tip, fresh, and the contract reads shared by signing requests read again.</summary>
        private static void At(long tip)
        {
            Globals.LastBlock = new Block { Height = tip, Hash = BlockchainData.GetBlockByHeight(tip)?.Hash ?? $"tip{tip}", Timestamp = TimeUtil.GetTime() };
            BaseValidatorSyncService.SignerViewCache = null;
            BaseValidatorSyncService.PendingCache = null;
            BaseValidatorSyncService.PendingChangeCache = null;
        }

        private static void Slashed(V v, long? at)
        {
            var row = Bonds().FindById(v.Address);
            row.SlashedAtHeight = at;
            Bonds().Upsert(row);
        }

        private BaseBridgeService.PendingRemoval Pending(IEnumerable<string> validators, long eta, long height) =>
            new(validators.ToList(), Array.Empty<string>(), eta, height) { Nonce = Nonce };

        /// <summary>An EJECTED request as a validator on the contract sends it, signed with its key.</summary>
        private BaseValidatorSyncService.ValidatorUpdateSignRequest Ejecting(long height, params string[] targets) => By(_v[0], new()
            { Action = BaseValidatorSyncService.Ejected, TargetAddresses = targets, VfxBlockHeight = height, AdminNonce = Nonce.ToString() });

        private static BaseValidatorSyncService.ValidatorUpdateSignRequest By(V requester, BaseValidatorSyncService.ValidatorUpdateSignRequest req)
        {
            req.RequesterPublicKey = requester.Pub;
            req.RequesterSignature = VerifiedXCore.Services.SignatureService.CreateSignature(BaseValidatorSyncService.RequestMessage(req), requester.Key, requester.Pub);
            return req;
        }

        private static string Digest(long height, params string[] targets) =>
            Convert.ToHexString(VbtcbTypedData.ProposeRemovalDigestV6(targets, height, Nonce, BaseBridgeService.BaseChainId, Contract));

        private static async Task<string> Refusal(BaseValidatorSyncService.ValidatorUpdateSignRequest req)
        {
            BaseValidatorSyncService.SignerViewCache = null;
            BaseValidatorSyncService.PendingCache = null;
            BaseValidatorSyncService.PendingChangeCache = null;
            var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(req);
            Assert.Null(signature);
            return reason;
        }

        private async Task<string> Signed(BaseValidatorSyncService.ValidatorUpdateSignRequest req)
        {
            BaseValidatorSyncService.SignerViewCache = null;
            BaseValidatorSyncService.PendingCache = null;
            BaseValidatorSyncService.PendingChangeCache = null;
            var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(req);
            Assert.True(signature != null, reason);
            var digest = VbtcbTypedData.ProposeRemovalDigestV6(req.TargetAddresses, req.VfxBlockHeight, Nonce, BaseBridgeService.BaseChainId, Contract);
            Assert.Equal(_v[0].Base, ValidatorEthKeyService.RecoverSigner(digest, signature, personalMessage: false)!.ToLowerInvariant());
            return signature!;
        }

        [Fact]
        public async Task AnEjectedSeatsRemoval_IsSignedOnlyOnce30DeepBelowACertifiedBlock_AndOnlyAsTheV6Contract()
        {
            var ejected = _v[3];
            Slashed(ejected, Slash);
            _certified.Add(Slash + 1);

            // 29 blocks deep: not yet, even with the next block certified.
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth - 1);
            Assert.Contains("is not ejected on this node's chain", await Refusal(Ejecting(Slash, ejected.Base)));

            // 30 deep, below a certified block: signed, for the block that ejected it.
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);
            await Signed(Ejecting(Slash, ejected.Base));
            Assert.Equal(new Dictionary<string, long> { [ejected.Base] = Slash }, new Dictionary<string, long>(BaseSignerSetPolicy.EjectedForRemovalAt(Globals.LastBlock.Height)));

            // Its fields are this node's own: the height is the ejecting block's, the nonce the contract's, the target on it.
            Assert.Contains("VfxBlockHeight is not the block", await Refusal(Ejecting(Slash + 1, ejected.Base)));
            Assert.Contains("Admin nonce", await Refusal(By(_v[0], new BaseValidatorSyncService.ValidatorUpdateSignRequest
                { Action = BaseValidatorSyncService.Ejected, TargetAddresses = new[] { ejected.Base }, VfxBlockHeight = Slash, AdminNonce = (Nonce - 1).ToString() })));
            var keep = _onContract;
            _onContract = _v.Where(v => v != ejected).Select(v => v.Base).ToArray();
            Assert.Contains("must be a validator on the contract", await Refusal(Ejecting(Slash, ejected.Base)));
            _onContract = new[] { _v[0].Base, _v[1].Base, ejected.Base };                  // removing it would leave two
            Assert.Contains("fewer than 3 validators", await Refusal(Ejecting(Slash, ejected.Base)));
            _onContract = keep;

            // Below the burn height no slash mark is read; below the V6 height the message is not this contract's.
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Contains("is not ejected", await Refusal(Ejecting(Slash, ejected.Base)));
            Globals.SlashBurnHeight = Gate;
            Globals.BaseBridgeV6Height = long.MaxValue;
            Assert.Contains("V6 contract's message", await Refusal(Ejecting(Slash, ejected.Base)));
            Globals.BaseBridgeV6Height = 1;
            await Signed(Ejecting(Slash, ejected.Base));
        }

        /// <summary>
        /// This node's account stored as an older wallet's import stored it (its key as a negative number): the removal is
        /// signed by the Base address its public key lists, the one on the contract.
        /// </summary>
        [Fact]
        public async Task AValidatorOnALegacyStoredKey_SignsTheRemovalAsItsListedBaseAddress()
        {
            LegacyStoredKey.Store(_v[0].Address);
            var ejected = _v[3];
            Slashed(ejected, Slash);
            _certified.Add(Slash + 1);
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);
            await Signed(Ejecting(Slash, ejected.Base));
        }

        [Fact]
        public async Task AnEjectionWithoutACertifiedBlockAboveIt_IsNotSigned()
        {
            var ejected = _v[2];
            Slashed(ejected, Slash);
            At(Slash + 100);

            // Deep, but no block above it carries a valid certificate: not signed. The ejecting block's own does not count.
            _certified.Add(Slash);
            Assert.Contains("is not ejected on this node's chain", await Refusal(Ejecting(Slash, ejected.Base)));
            // One past the search above the ejection: still not.
            _certified.Add(Slash + 1 + BaseSignerSetPolicy.CertifiedSearchBlocks);
            Assert.Contains("is not ejected on this node's chain", await Refusal(Ejecting(Slash, ejected.Base)));

            // A certified block above it: signed.
            _certified.Add(Slash + 5);
            await Signed(Ejecting(Slash, ejected.Base));

            // That block replaced by a reorganisation with one that is not certified: not signed again, though it was found before.
            _certified.Remove(Slash + 5);
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == Slash + 5);
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = Slash + 5, Hash = $"replaced-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
            Assert.Contains("is not ejected on this node's chain", await Refusal(Ejecting(Slash, ejected.Base)));
        }

        [Fact]
        public async Task AnEjectionAReorganisationUndoesBelow30Deep_IsNeverSigned_AndOneOnTheNewBranchWaitsItsOwnDepth()
        {
            var ejected = _v[4];
            for (var h = Slash + 1; h <= Slash + BaseSignerSetPolicy.CertifiedSearchBlocks + 40; h++) _certified.Add(h);
            Slashed(ejected, Slash);
            At(Slash + 20);
            Assert.Contains("is not ejected", await Refusal(Ejecting(Slash, ejected.Base)));

            // A reorganisation 20 deep replaces the block that ejected it (the rollback takes the slash mark off): the chain
            // goes on past the old depth, and nothing is signed for it.
            Slashed(ejected, null);
            At(Slash + 40);
            Assert.Contains("is not ejected", await Refusal(Ejecting(Slash, ejected.Base)));
            Assert.Empty(BaseSignerSetPolicy.EjectionsAt(Slash + 40));

            // The new branch ejects it at block 175: signed only 30 blocks on, for that block.
            const long again = Slash + 25;
            Slashed(ejected, again);
            Assert.Contains("is not ejected", await Refusal(Ejecting(again, ejected.Base)));
            At(again + BaseSignerSetPolicy.EjectionRemovalDepth);
            Assert.Contains("VfxBlockHeight is not the block", await Refusal(Ejecting(Slash, ejected.Base)));
            await Signed(Ejecting(again, ejected.Base));
        }

        [Fact]
        public async Task AProposalNamingAnyAddressNotEjectedAtDepth_IsRefusedWhole()
        {
            var (deep, shallow, live) = (_v[1], _v[2], _v[3]);
            for (var h = Slash + 1; h <= 300; h++) _certified.Add(h);
            Slashed(deep, Slash);
            Slashed(shallow, Slash + 20);
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);
            string[] Sorted(params V[] vs) => vs.Select(v => v.Base).OrderBy(a => a, StringComparer.Ordinal).ToArray();

            // An ejected seat beside one still in P, or beside one ejected too recently: refused, whatever order.
            Assert.Contains($"{live.Base} is not ejected", await Refusal(Ejecting(Slash, Sorted(deep, live))));
            Assert.Contains($"{shallow.Base} is not ejected", await Refusal(Ejecting(Slash + 20, Sorted(deep, shallow))));
            Assert.Contains("ascending", await Refusal(Ejecting(Slash, Sorted(deep, live).Reverse().ToArray())));
            Assert.Contains("ascending", await Refusal(Ejecting(Slash, deep.Base, deep.Base)));
            Assert.Contains("Invalid target", await Refusal(Ejecting(Slash)));
            // An address that is no validator's key at all is not ejected either.
            Assert.Contains("is not ejected", await Refusal(Ejecting(Slash, "0x" + new string('0', 39) + "1")));

            // The deep one alone is signed; both once the second is deep, for the later block.
            await Signed(Ejecting(Slash, deep.Base));
            At(Slash + 20 + BaseSignerSetPolicy.EjectionRemovalDepth);
            await Signed(Ejecting(Slash + 20, Sorted(deep, shallow)));
        }

        [Fact]
        public async Task RepeatedRequestsGetTheSameSignature_AndNoSecondProposalIsSignedWhileOneStands()
        {
            var ejected = _v[1];
            _certified.Add(Slash + 1);
            Slashed(ejected, Slash);
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);

            var first = await Signed(Ejecting(Slash, ejected.Base));
            Assert.Equal(first, await Signed(Ejecting(Slash, ejected.Base)));

            // Once a removal is pending (this one, or any other), nothing more is signed until it is carried out, cancelled or lapses.
            var now = TimeUtil.GetTime();
            _pending = Pending(new[] { ejected.Base }, now + 3_600, Slash);
            Assert.Contains("already pending", await Refusal(Ejecting(Slash, ejected.Base)));
            _pending = Pending(new[] { _v[2].Base }, now - 60, Slash);
            Assert.Contains("already pending", await Refusal(Ejecting(Slash, ejected.Base)));
            _pending = Pending(new[] { ejected.Base }, now - BaseValidatorSyncService.ProposalGraceSeconds - 60, Slash);   // lapsed
            Assert.Equal(first, await Signed(Ejecting(Slash, ejected.Base)));

            // Carried out: off the contract, so never signed again.
            _pending = new BaseBridgeService.PendingRemoval(Array.Empty<string>(), Array.Empty<string>(), 0);
            _onContract = _onContract.Where(b => b != ejected.Base).ToArray();
            Assert.Contains("must be a validator on the contract", await Refusal(Ejecting(Slash, ejected.Base)));
        }

        [Fact]
        public async Task TheVetoLeavesARemovalOfAnEjectedSeatAlone_AndTheChangePointDropsIt()
        {
            var ejected = _v[2];
            Slashed(ejected, Slash);
            At(Slash + 5);                                                   // shallow: the veto leaves it alone at any depth
            BaseValidatorSyncService.ValidatorUpdateSignRequest Cancel() => new() { Action = "CANCEL", VfxBlockHeight = 0, AdminNonce = Nonce.ToString() };

            _pending = Pending(new[] { ejected.Base }, TimeUtil.GetTime() + 3_600, Slash);
            Assert.Contains("No pending removal names a seat", await Refusal(Cancel()));
            Assert.Null(BaseValidatorSyncService.LiveTargetOf(_pending, Globals.LastBlock.Height, Nonce));

            // One that also names a seat still in P is vetoed, on that seat's account.
            _pending = Pending(new[] { ejected.Base, _v[3].Base }.OrderBy(a => a, StringComparer.Ordinal), TimeUtil.GetTime() + 3_600, Slash);
            BaseValidatorSyncService.PendingCache = null;
            var (ok, why) = await BaseValidatorSyncService.AuthorizeAsync(Cancel());
            Assert.True(ok != null, why);
            Assert.Equal(_v[3].Base, BaseValidatorSyncService.LiveTargetOf(_pending, Globals.LastBlock.Height, Nonce));

            // Below the burn height the slash mark is not read: a removal of that seat is vetoed as before.
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Equal(ejected.Base, BaseValidatorSyncService.LiveTargetOf(Pending(new[] { ejected.Base }, TimeUtil.GetTime() + 3_600, Slash), Globals.LastBlock.Height, Nonce));
            Globals.SlashBurnHeight = Gate;

            // At the change point after the ejection the seat is Out with no exit point (B3): the Base list in force drops it.
            Assert.Contains(ejected.Base, BaseSignerSetPolicy.TargetV6(1, Globals.LastBlock.Height + 1)!);
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = 1, Members = _v.Where(v => v != ejected).Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = _v.Count - 1,
            });
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                .Upsert(new ValidatorSeatRow { Address = ejected.Address, State = SeatState.Out, ExitPointHeight = 0 });
            Assert.DoesNotContain(ejected.Base, BaseSignerSetPolicy.TargetV6(1, Globals.LastBlock.Height + 1)!);
        }

        /// <summary>
        /// The sync end to end, every validator answering through its validator API: the validator in turn proposes the removal
        /// once the ejection is 30 deep below a certified block, with a majority's signatures in signer order; nothing while a
        /// removal stands; and once one naming only ejected seats is due, it is carried out. One naming a seat still in P is not.
        /// </summary>
        [Fact]
        public async Task TheSyncProposesTheRemovalAtEjection_AndCarriesItOutWhenDue()
        {
            var seed = VrfSeed.SeedMaterialAt(Slash)!;
            var order = _v.OrderBy(v => BaseSignerSetPolicy.RankOf(seed, v.Base), StringComparer.Ordinal).ToList();
            var (me, second, ejected) = (order[0], order[1], order[4]);
            Globals.ValidatorAddress = me.Address;
            Globals.HttpClientFactory = new BaseSignerSetTests.ValidatorNetwork(Enumerable.Range(0, _v.Count).ToDictionary(IpOf, i => _v[i].Address));
            Slashed(ejected, Slash);
            for (var h = Slash + 1; h <= 300; h++) _certified.Add(h);

            async Task<List<(string Function, object[] Args)>> Pass()
            {
                lock (_sent) _sent.Clear();
                BaseValidatorSyncService.SignerViewCache = null;
                BaseValidatorSyncService.PendingCache = null;
                await BaseValidatorSyncService.SyncOnceAsync();
                System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
                lock (_sent) return _sent.ToList();
            }

            // 29 deep: nothing.
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth - 1);
            Assert.Empty(await Pass());

            // 30 deep: the validator first in turn proposes it; the next in turn waits its blocks.
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);
            Globals.ValidatorAddress = second.Address;
            Assert.Empty(await Pass());
            Globals.ValidatorAddress = me.Address;
            var (fn, args) = Assert.Single(await Pass());
            Assert.Equal("proposeRemoval", fn);
            Assert.Equal(new[] { ejected.Base }, (List<string>)args[0]);
            Assert.Equal(new System.Numerics.BigInteger(Slash), args[1]);
            var digest = VbtcbTypedData.ProposeRemovalDigestV6(new[] { ejected.Base }, Slash, Nonce, BaseBridgeService.BaseChainId, Contract);
            var signers = ((List<byte[]>)args[2]).Select(s => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(s), personalMessage: false)!.ToLowerInvariant()).ToList();
            Assert.True(signers.Count >= _v.Count / 2 + 1);
            Assert.Equal(signers.OrderBy(s => s, StringComparer.Ordinal).Distinct(), signers);
            Assert.All(signers, s => Assert.Contains(s, _onContract));
            Assert.Equal(Digest(Slash, ejected.Base), Convert.ToHexString(digest));

            // The next in turn steps in SubmitTurnBlocks later, if it is still to be done (a node that never saw the first
            // proposal land: each node keeps its own memory of the proposals it saw, and this process plays both).
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth + BaseValidatorSyncService.SubmitTurnBlocks);
            BaseValidatorSyncService.ForgetEjectedAttempts();
            Globals.ValidatorAddress = second.Address;
            Assert.Equal("proposeRemoval", Assert.Single(await Pass()).Function);
            Globals.ValidatorAddress = me.Address;

            // Pending and not yet due: nothing. Due, naming only the ejected seat: carried out.
            var now = TimeUtil.GetTime();
            _pending = Pending(new[] { ejected.Base }, now + 3_600, Slash);
            Assert.Empty(await Pass());
            _pending = Pending(new[] { ejected.Base }, now - (long)_v.Count * BaseValidatorSyncService.CancelTurnMinutes * 60, Slash);
            Assert.Equal("executeRemoval", Assert.Single(await Pass()).Function);

            // Due, but naming a seat still in P: left to its proposer and the veto.
            _pending = Pending(new[] { ejected.Base, _v.First(v => v != ejected).Base }.OrderBy(a => a, StringComparer.Ordinal), now - 3_600 * 5, Slash);
            Assert.DoesNotContain(await Pass(), s => s.Function is "executeRemoval" or "proposeRemoval");
        }

        /// <summary>One sync pass as the validator <paramref name="me"/>, every validator answering through its validator API.</summary>
        private async Task<List<(string Function, object[] Args)>> SyncPass(V me)
        {
            Globals.ValidatorAddress = me.Address;
            Globals.HttpClientFactory = new BaseSignerSetTests.ValidatorNetwork(Enumerable.Range(0, _v.Count).ToDictionary(IpOf, i => _v[i].Address));
            lock (_sent) _sent.Clear();
            BaseValidatorSyncService.SignerViewCache = null;
            BaseValidatorSyncService.PendingCache = null;
            BaseValidatorSyncService.PendingChangeCache = null;
            await BaseValidatorSyncService.SyncOnceAsync();
            System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
            lock (_sent) return _sent.ToList();
        }

        private static bool Proposes(List<(string Function, object[] Args)> sent) => sent.Any(s => s.Function == "proposeRemoval");

        /// <summary>
        /// Slashed seats still on the contract can veto their own removal. A removal that went away without being carried out
        /// is not proposed again the next minute: only after a wait that doubles each time, and never once a change point
        /// above the ejection has passed (the change removes the seats then).
        /// </summary>
        [Fact]
        public async Task ARemovalVetoedAway_IsProposedAgainOnlyAfterADoublingWait_AndNotAfterTheChangePoint()
        {
            var seed = VrfSeed.SeedMaterialAt(Slash)!;
            var order = _v.OrderBy(v => BaseSignerSetPolicy.RankOf(seed, v.Base), StringComparer.Ordinal).ToList();
            var (me, ejected) = (order[0], order[4]);
            Slashed(ejected, Slash);
            for (var h = Slash + 1; h <= 300; h++) _certified.Add(h);
            var clock = DateTime.UtcNow;
            BaseValidatorSyncService.Clock = () => clock;
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);

            // Proposed; then vetoed before this node read it pending.
            Assert.True(Proposes(await SyncPass(me)));
            clock += TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));                                        // not the next minute
            clock += BaseValidatorSyncService.EjectedProposalVisibleWait;
            Assert.False(Proposes(await SyncPass(me)));                                        // gone: the wait starts
            clock += BaseValidatorSyncService.EjectedRetryFirstWait - TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));
            clock += TimeSpan.FromMinutes(2);
            Assert.True(Proposes(await SyncPass(me)));                                         // proposed again after it

            // Read pending this time, then vetoed: the wait doubles.
            _pending = Pending(new[] { ejected.Base }, TimeUtil.GetTime() + 3_600, Slash);
            Assert.False(Proposes(await SyncPass(me)));
            _pending = new BaseBridgeService.PendingRemoval(Array.Empty<string>(), Array.Empty<string>(), 0);
            clock += BaseValidatorSyncService.EjectedProposalVisibleWait + TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));
            clock += BaseValidatorSyncService.EjectedRetryFirstWait + TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));                                        // one wait is not enough now
            clock += BaseValidatorSyncService.EjectedRetryFirstWait;

            // A change point above the ejection has passed: never again, however long it waits.
            var priorBlocks = Globals.SeatChangePointBlocks;
            Globals.SeatChangePointBlocks = 100;                                               // change points at 101, 201, ...
            At(260);
            Assert.True(ValidatorSeats.ChangePointAtOrBelow(260) > Slash);
            Assert.False(Proposes(await SyncPass(me)));
            clock += TimeSpan.FromDays(30);
            Assert.False(Proposes(await SyncPass(me)));
            // Only the change point held it: with none past the ejection, the doubled wait is over.
            Globals.SeatChangePointBlocks = priorBlocks;
            At(260);
            Assert.True(Proposes(await SyncPass(me)));
        }

        /// <summary>
        /// The contract is read at the providers' finalized block, which trails Base's newest by however long Base takes to
        /// finalize. A removal this node proposed that is not final yet is absent there: that is not a veto, however long
        /// it lasts, and it is not proposed again meanwhile. Once it is read pending and then really vetoed, the first wait
        /// applies, not a doubled one.
        /// </summary>
        [Fact]
        public async Task ARemovalStillOnItsWayToFinality_IsNotCountedAsVetoed_HoweverLongBaseTakes()
        {
            var seed = VrfSeed.SeedMaterialAt(Slash)!;
            var order = _v.OrderBy(v => BaseSignerSetPolicy.RankOf(seed, v.Base), StringComparer.Ordinal).ToList();
            var (me, ejected) = (order[0], order[4]);
            Slashed(ejected, Slash);
            for (var h = Slash + 1; h <= 300; h++) _certified.Add(h);
            var clock = DateTime.UtcNow;
            BaseValidatorSyncService.Clock = () => clock;
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);
            _finalityLag = 100_000;                                                            // far longer than 30 minutes of Base blocks

            Assert.True(Proposes(await SyncPass(me)));
            clock += TimeSpan.FromMinutes(45);
            Assert.False(Proposes(await SyncPass(me)));                                        // absent at the finalized block: not a veto
            clock += BaseValidatorSyncService.EjectedRetryFirstWait + TimeSpan.FromHours(1);
            Assert.False(Proposes(await SyncPass(me)));                                        // nor proposed again while it lands

            // Finality catches up: it is read pending. Then it is vetoed, and that absence is read past the block it was pending at.
            _finalityLag = 0;
            _pending = Pending(new[] { ejected.Base }, TimeUtil.GetTime() + 3_600, Slash);
            Assert.False(Proposes(await SyncPass(me)));
            _pending = new BaseBridgeService.PendingRemoval(Array.Empty<string>(), Array.Empty<string>(), 0);
            clock += BaseValidatorSyncService.EjectedProposalVisibleWait + TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));                                        // gone: the wait starts
            clock += BaseValidatorSyncService.EjectedRetryFirstWait - TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));
            clock += TimeSpan.FromMinutes(2);
            Assert.True(Proposes(await SyncPass(me)));                                         // the first wait: the lag was not counted
        }

        /// <summary>
        /// A removal that really went away (vetoed) counts as gone once it is absent at a finalized block at or past the one
        /// it landed in, and the wall-clock floor has passed. When the block it landed in is not known (no receipt came), the
        /// absence counts only after the longer wait.
        /// </summary>
        [Fact]
        public async Task AVetoReadAtAFinalizedBlockPastTheProposal_StartsTheWait_AndAnUnplacedOneWaitsLonger()
        {
            var seed = VrfSeed.SeedMaterialAt(Slash)!;
            var order = _v.OrderBy(v => BaseSignerSetPolicy.RankOf(seed, v.Base), StringComparer.Ordinal).ToList();
            var (me, ejected) = (order[0], order[4]);
            Slashed(ejected, Slash);
            for (var h = Slash + 1; h <= 300; h++) _certified.Add(h);
            var clock = DateTime.UtcNow;
            BaseValidatorSyncService.Clock = () => clock;
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);

            // Lands, is vetoed before this node reads it pending. Read behind the block it landed in: not yet gone.
            _finalityLag = 1_000;
            Assert.True(Proposes(await SyncPass(me)));
            clock += BaseValidatorSyncService.EjectedProposalVisibleWait + TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));
            clock += BaseValidatorSyncService.EjectedRetryFirstWait + TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));                                        // the wait has not started
            // Read past it: gone, and the wait starts now.
            _finalityLag = 0;
            Assert.False(Proposes(await SyncPass(me)));
            clock += BaseValidatorSyncService.EjectedRetryFirstWait - TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));
            clock += TimeSpan.FromMinutes(2);
            _receiptBlockKnown = false;
            Assert.True(Proposes(await SyncPass(me)));                                         // proposed again; no receipt this time

            // No receipt said where that one landed: its absence counts only after the longer wait.
            clock += BaseValidatorSyncService.EjectedProposalVisibleWait + TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));
            clock += BaseValidatorSyncService.EjectedProposalUnplacedWait - BaseValidatorSyncService.EjectedProposalVisibleWait;
            Assert.False(Proposes(await SyncPass(me)));                                        // gone: the doubled wait starts
            clock += BaseValidatorSyncService.EjectedRetryFirstWait * 2 - TimeSpan.FromMinutes(1);
            Assert.False(Proposes(await SyncPass(me)));
            clock += TimeSpan.FromMinutes(2);
            Assert.True(Proposes(await SyncPass(me)));
        }

        /// <summary>
        /// The validator API signs only the very removal this node would propose (the ejected seats on the contract, from the
        /// lowest, as many as keep its minimum), and only for a validator on the contract: a part of it pushed alone would hold
        /// the rest back for the contract's delay.
        /// </summary>
        [Fact]
        public async Task OnlyTheExactRemovalIsSigned_AndOnlyForAValidatorOnTheContract()
        {
            var (a, b) = (_v[1], _v[2]);
            for (var h = Slash + 1; h <= 300; h++) _certified.Add(h);
            Slashed(a, Slash);
            Slashed(b, Slash);
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);
            var both = new[] { a.Base, b.Base }.OrderBy(x => x, StringComparer.Ordinal).ToArray();

            // A proper part of the ejected seats: refused; both: signed.
            Assert.Contains("Not the removal this node proposes", await Refusal(Ejecting(Slash, both[0])));
            Assert.Contains("Not the removal this node proposes", await Refusal(Ejecting(Slash, both[1])));
            await Signed(Ejecting(Slash, both));

            // A requester off the contract, none, or one whose signature is not over this request: refused.
            var outsider = NewKey();
            Assert.Equal(BaseValidatorSyncService.EjectedRequestedByMemberReason, await Refusal(By(outsider, new BaseValidatorSyncService.ValidatorUpdateSignRequest
                { Action = BaseValidatorSyncService.Ejected, TargetAddresses = both, VfxBlockHeight = Slash, AdminNonce = Nonce.ToString() })));
            Assert.Equal(BaseValidatorSyncService.EjectedRequestedByMemberReason, await Refusal(new BaseValidatorSyncService.ValidatorUpdateSignRequest
                { Action = BaseValidatorSyncService.Ejected, TargetAddresses = both, VfxBlockHeight = Slash, AdminNonce = Nonce.ToString() }));
            var altered = Ejecting(Slash, both);
            altered.TargetAddresses = new[] { both[0] };
            Assert.Equal(BaseValidatorSyncService.EjectedRequestedByMemberReason, await Refusal(altered));

            // Four on the contract: only the lowest ejected seat leaves, the other waits; any other list is refused.
            _onContract = new[] { _v[0].Base, _v[3].Base, a.Base, b.Base };
            Assert.Contains("fewer than 3 validators", await Refusal(Ejecting(Slash, both)));
            Assert.Contains("Not the removal this node proposes", await Refusal(Ejecting(Slash, both[1])));
            await Signed(Ejecting(Slash, both[0]));
        }

        /// <summary>
        /// Four validators, one ejected, and a validator change pending that removes another: whichever ran second would
        /// revert (two left), and the one stuck pending would hold back every proposal of its kind until it lapsed. The
        /// ejected seat's removal counts the pending change, and the change counts a pending removal.
        /// </summary>
        [Fact]
        public async Task AtFourValidators_ARemovalAndAPendingChangeKeepTheMinimumBetweenThem()
        {
            var ejected = _v[3];
            _onContract = _v.Take(4).Select(v => v.Base).ToArray();
            for (var h = Slash + 1; h <= 300; h++) _certified.Add(h);
            Slashed(ejected, Slash);
            At(Slash + BaseSignerSetPolicy.EjectionRemovalDepth);
            var now = TimeUtil.GetTime();

            // No change pending: signed.
            await Signed(Ejecting(Slash, ejected.Base));

            // A change pending that removes another: 4 - 2 = 2. Not signed, and not proposed.
            _change = new(Array.Empty<string>(), new[] { _v[2].Base }, now + 3_600);
            Assert.Contains("Beside the pending validator change", await Refusal(Ejecting(Slash, ejected.Base)));
            var seed = VrfSeed.SeedMaterialAt(Slash)!;
            var first = _v.Take(4).OrderBy(v => BaseSignerSetPolicy.RankOf(seed, v.Base), StringComparer.Ordinal).First();
            Assert.False(Proposes(await SyncPass(first)));
            Globals.ValidatorAddress = _v[0].Address;

            // The same change removing the ejected seat itself, or seating one beside the removal: 3 kept, signed.
            _change = new(Array.Empty<string>(), new[] { ejected.Base }, now + 3_600);
            await Signed(Ejecting(Slash, ejected.Base));
            _change = new(new[] { _v[4].Base }, new[] { _v[2].Base }, now + 3_600);
            await Signed(Ejecting(Slash, ejected.Base));
            // A change past its grace can no longer run: not counted.
            _change = new(Array.Empty<string>(), new[] { _v[2].Base }, now - BaseValidatorSyncService.ProposalGraceSeconds - 60);
            await Signed(Ejecting(Slash, ejected.Base));
            Assert.True(Proposes(await SyncPass(first)));

            // The other way: a change computed beside a pending removal of the ejected seat leaves the other seat for later.
            string[] target = { _v[0].Base, _v[1].Base, ejected.Base };                          // the seats drop _v[2]
            Assert.Equal(new[] { _v[2].Base }, BaseSignerSetPolicy.ChangeTo(1, target, _onContract, "seed").Remove);
            Assert.Empty(BaseSignerSetPolicy.ChangeTo(1, target, _onContract, "seed", new[] { ejected.Base }).Remove);
            Assert.Equal(new[] { _v[2].Base }, BaseSignerSetPolicy.ChangeTo(1, target, _onContract, "seed", new[] { _v[2].Base }).Remove);
            Assert.Equal(2, BaseSignerSetPolicy.LeftAfter(_onContract, new[] { _v[2].Base }, 0, new[] { ejected.Base }));
            Assert.Equal(3, BaseSignerSetPolicy.LeftAfter(_onContract, new[] { _v[2].Base }, 1, new[] { ejected.Base }));
        }

        /// <summary>
        /// The ejections are read from the bonds and the contact window once per tip: the validator API, the veto pass and the
        /// sync share the read. A new tip reads them again, and so does a rollback that replaces the tip.
        /// </summary>
        [Fact]
        public void TheEjectionsAreReadOncePerTip_AndAgainOnANewTipOrARollback()
        {
            var ejected = _v[1];
            for (var h = Slash + 1; h <= 300; h++) _certified.Add(h);
            Slashed(ejected, Slash);
            var tip = Slash + BaseSignerSetPolicy.EjectionRemovalDepth;
            At(tip);

            var scans = BaseSignerSetPolicy.EjectionScans;
            Assert.Contains(ejected.Base, BaseSignerSetPolicy.EjectionsAt(tip).Keys);
            Assert.Contains(ejected.Base, BaseSignerSetPolicy.EjectionsAt(tip).Keys);
            Assert.Contains(ejected.Base, BaseSignerSetPolicy.EjectedForRemovalAt(tip).Keys);
            Assert.Null(BaseValidatorSyncService.LiveTargetOf(Pending(new[] { ejected.Base }, TimeUtil.GetTime() + 3_600, Slash), tip, Nonce));
            Assert.Equal(scans + 1, BaseSignerSetPolicy.EjectionScans);

            // A new tip: read again.
            At(tip + 1);
            Assert.Contains(ejected.Base, BaseSignerSetPolicy.EjectionsAt(tip + 1).Keys);
            Assert.Equal(scans + 2, BaseSignerSetPolicy.EjectionScans);

            // A rollback replaces the tip with a block of another branch, on which the slash mark is gone: read again, and empty.
            Slashed(ejected, null);
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == tip + 1);
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = tip + 1, Hash = $"branch-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
            At(tip + 1);
            Assert.Empty(BaseSignerSetPolicy.EjectionsAt(tip + 1));
            Assert.Equal(scans + 3, BaseSignerSetPolicy.EjectionScans);
            Assert.Equal(ejected.Base, BaseValidatorSyncService.LiveTargetOf(Pending(new[] { ejected.Base }, TimeUtil.GetTime() + 3_600, Slash), tip + 1, Nonce));
            Assert.Equal(scans + 3, BaseSignerSetPolicy.EjectionScans);
        }

        /// <summary>
        /// Two VFX addresses can give one Base address (a heartbeat names a key): a slashed address ejects the Base address of
        /// its own key only. One whose latest heartbeat gives another's key ejects neither its own nor the other's.
        /// </summary>
        [Fact]
        public void AnEjectionIsByTheSlashedAddressesOwnKey_WhenTwoAddressesGiveOneBaseAddress()
        {
            var (claimant, owner, wanderer) = (_v[1], _v[2], _v[3]);
            var stranger = NewKey();                                                           // no registration of its own
            Transaction Heartbeat(V from, string key, int i) => new()
            {
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = from.Address, ToAddress = from.Address, Hash = "hb" + i,
                Data = JsonConvert.SerializeObject(new { FrostPublicKey = key, IPAddress = IpOf(i) }),
            };
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == 20);
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = 20, Hash = $"hb-{Guid.NewGuid():N}",
                Transactions = new List<Transaction> { Heartbeat(claimant, owner.Pub, 1), Heartbeat(wanderer, stranger.Pub, 3) },
            });

            // Both slashed, the claimant later: the owner's Base address is ejected by the owner's own slash.
            Slashed(claimant, Slash + 10);
            Slashed(owner, Slash);
            Slashed(wanderer, Slash);
            At(200);
            var ejections = BaseSignerSetPolicy.EjectionsAt(200);
            Assert.Equal(Slash, ejections[owner.Base]);
            Assert.DoesNotContain(stranger.Base, ejections.Keys);                              // the wanderer gave the stranger's key
            Assert.DoesNotContain(claimant.Base, ejections.Keys);
            Assert.DoesNotContain(wanderer.Base, ejections.Keys);

            // The owner unslashed: its address is not ejected, though the claimant giving its key is.
            Slashed(owner, null);
            At(201);
            Assert.DoesNotContain(owner.Base, BaseSignerSetPolicy.EjectionsAt(201).Keys);
        }

        // ── A removal carried out after the ejected seat's last contact left the window ─────────────────────────────

        /// <summary>The tip <see cref="FarPast"/> moves to: the contact window (3,200 blocks there) no longer reaches the registrations at block 10.</summary>
        private const long FarTip = 4_000;

        /// <summary>
        /// Change points every 1,000 blocks and a 1,200-block hold, so the contact window is 3,200 blocks; the chain runs on to
        /// <see cref="FarTip"/> with every seat in P at its change point and a heartbeat at <see cref="FarTip"/> - 10 from each
        /// validator but <paramref name="quiet"/>, whose last contact is its registration at block 10.
        /// </summary>
        private void FarPast(params V[] quiet)
        {
            Globals.SeatChangePointBlocks = 1_000;
            Globals.SigningRecordBlocks = 600;
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = ValidatorSeats.ChangePointAtOrBelow(FarTip), Members = _v.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = _v.Count,
            });
            for (var h = FarTip - 100; h <= FarTip + 1; h++)
                BlockchainData.GetBlocks().InsertSafe(h == FarTip - 10
                    ? new Block
                    {
                        Height = h, Hash = $"hb-{Guid.NewGuid():N}",
                        Transactions = _v.Select((v, i) => (v, i)).Where(x => !quiet.Contains(x.v)).Select(x => new Transaction
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = x.v.Address, ToAddress = x.v.Address, Hash = "far" + x.i,
                            Data = JsonConvert.SerializeObject(new { FrostPublicKey = x.v.Pub, IPAddress = IpOf(x.i) }),
                        }).ToList(),
                    }
                    : new Block { Height = h, Hash = $"b{h}-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
            VBTCValidatorRegistry.InvalidateCache();
            At(FarTip);
            foreach (var v in quiet) Assert.DoesNotContain(v.Address, BaseSignerSetPolicy.SeatContactsV6(FarTip).Keys);
            Assert.Contains(_v.First(v => !quiet.Contains(v)).Address, BaseSignerSetPolicy.SeatContactsV6(FarTip).Keys);
        }

        private async Task<List<(string Function, object[] Args)>> RemoveEjectedPass(long tip)
        {
            lock (_sent) _sent.Clear();
            await BaseValidatorSyncService.RemoveEjectedV6Async(tip);
            lock (_sent) return _sent.ToList();
        }

        /// <summary>
        /// The contract's delay (up to 30 days) can outlast the window of contacts (about six days by default): a seat ejected
        /// by evidence stays ejected once its last registration or heartbeat leaves it, so the removal proposed for it is
        /// carried out when due, and the veto leaves it alone.
        /// </summary>
        [Fact]
        public async Task ARemovalDueAfterTheEjectedSeatsLastContactLeftTheWindow_IsCarriedOut_AndNotVetoed()
        {
            var ejected = _v[3];
            Slashed(ejected, Slash);
            _certified.Add(Slash + 1);
            FarPast(ejected);

            Assert.Equal(Slash, BaseSignerSetPolicy.EjectionsAt(FarTip)[ejected.Base]);
            Assert.Equal(Slash, BaseSignerSetPolicy.EjectedForRemovalAt(FarTip)[ejected.Base]);
            var now = TimeUtil.GetTime();
            _pending = Pending(new[] { ejected.Base }, now + 3_600, Slash);
            Assert.Null(BaseValidatorSyncService.LiveTargetOf(_pending, FarTip, Nonce));
            Assert.Empty(await RemoveEjectedPass(FarTip));                                    // not yet due

            _pending = Pending(new[] { ejected.Base }, now - (long)_v.Count * BaseValidatorSyncService.CancelTurnMinutes * 60, Slash);
            Assert.Null(BaseValidatorSyncService.LiveTargetOf(_pending, FarTip, Nonce));
            Assert.Equal("executeRemoval", Assert.Single(await RemoveEjectedPass(FarTip)).Function);

            // One that also names a seat in P with a fresh heartbeat is still vetoed on that seat's account, and not carried out.
            _pending = Pending(new[] { ejected.Base, _v[1].Base }.OrderBy(a => a, StringComparer.Ordinal), now - 3_600 * 5, Slash);
            Assert.Equal(_v[1].Base, BaseValidatorSyncService.LiveTargetOf(_pending, FarTip, Nonce));
            Assert.Empty(await RemoveEjectedPass(FarTip));

            // The slash undone by a reorganisation below it: the seat is not ejected, whatever was read before.
            Slashed(ejected, null);
            BaseSignerSetPolicy.ForgetEjections();
            Assert.DoesNotContain(ejected.Base, BaseSignerSetPolicy.EjectionsAt(FarTip).Keys);
        }

        /// <summary>
        /// A validator the contract no longer holds (a validator change took it off) is left out by executeRemoval: a due
        /// removal naming it beside ejected seats, or only it, is carried out (the contract clears it) rather than left to lapse
        /// and hold back the next removal.
        /// </summary>
        [Fact]
        public async Task ADueRemovalWhoseTargetsAValidatorChangeAlreadyTookOff_IsCarriedOut_AndNotVetoed()
        {
            var (ejected, gone) = (_v[3], _v[4]);
            Slashed(ejected, Slash);
            _certified.Add(Slash + 1);
            FarPast(ejected);
            var due = TimeUtil.GetTime() - (long)_v.Count * BaseValidatorSyncService.CancelTurnMinutes * 60;

            // The ejected seat itself taken off by a change, its last contact out of the window: cleared.
            _onContract = _v.Where(v => v != ejected).Select(v => v.Base).ToArray();
            _pending = Pending(new[] { ejected.Base }, due, Slash);
            Assert.Null(BaseValidatorSyncService.LiveTargetOf(_pending, FarTip, Nonce));
            Assert.Equal("executeRemoval", Assert.Single(await RemoveEjectedPass(FarTip)).Function);

            // An ejected seat still on the contract beside one a change took off that this node does not see ejected.
            _onContract = _v.Where(v => v != gone).Select(v => v.Base).ToArray();
            _pending = Pending(new[] { ejected.Base, gone.Base }.OrderBy(a => a, StringComparer.Ordinal), due, Slash);
            Assert.Equal("executeRemoval", Assert.Single(await RemoveEjectedPass(FarTip)).Function);

            // Every target gone from the contract: carried out, so the contract clears it.
            _onContract = _v.Where(v => v != gone && v != ejected).Select(v => v.Base).ToArray();
            Assert.Equal("executeRemoval", Assert.Single(await RemoveEjectedPass(FarTip)).Function);

            // A target still on the contract and not ejected: left to its proposer and the veto.
            _onContract = _v.Select(v => v.Base).ToArray();
            Assert.Empty(await RemoveEjectedPass(FarTip));
        }

        /// <summary>
        /// Signing a new removal of a seat whose last contact left the window keeps its rules: a block with a valid V2
        /// certificate above the ejection, and 30 blocks on top of it.
        /// </summary>
        [Fact]
        public async Task ANewRemovalOfASeatPastItsLastContact_IsSignedOnly30DeepBelowACertifiedBlock()
        {
            var (old, recent) = (_v[3], _v[2]);
            Slashed(old, Slash);
            FarPast(old);

            // No certified block above the old ejection: refused, though it is ejected.
            Assert.Contains(old.Base, BaseSignerSetPolicy.EjectionsAt(FarTip).Keys);
            Assert.Contains("is not ejected on this node's chain", await Refusal(Ejecting(Slash, old.Base)));
            _certified.Add(Slash + 1);
            await Signed(Ejecting(Slash, old.Base));

            // A seat ejected 29 blocks below the tip waits for the 30th; then the two go together, at the later ejection.
            var at = FarTip - BaseSignerSetPolicy.EjectionRemovalDepth + 1;
            Slashed(recent, at);
            _certified.Add(at + 1);
            At(FarTip);
            BaseSignerSetPolicy.ForgetEjections();
            Assert.Contains("is not ejected on this node's chain", await Refusal(Ejecting(at, recent.Base)));
            At(FarTip + 1);
            var both = new[] { old.Base, recent.Base }.OrderBy(a => a, StringComparer.Ordinal).ToArray();
            await Signed(Ejecting(at, both));
        }

        /// <summary>
        /// A corrected slash ejects a Base address only up to its lift (ValidatorBond.SlashLiftHeight: the block after both the
        /// correction and the first change point above the slash), as every other read of the slash: until then it is ejected
        /// as any slashed address is, and from then on it is not, so its seat is no longer proposed for removal on Base. A slash
        /// not corrected beside it stays ejected.
        /// </summary>
        [Fact]
        public void ACorrectedSlash_EjectsOnlyUntilItsLift()
        {
            Globals.SeatChangePointBlocks = 100;                       // change points 101 and 201: the slash at 150 is ejected at 201
            var (corrected, burned) = (_v[1], _v[2]);
            var row = Bonds().FindById(corrected.Address);
            (row.SlashedAtHeight, row.SlashCorrectedAtHeight) = (Slash, Slash + 10);
            Bonds().Upsert(row);
            Slashed(burned, Slash);
            var lift = ValidatorBond.SlashLiftHeight(row);
            Assert.Equal(202L, lift);

            // Corrected, not yet lifted: ejected, as the seats and the funds paths still read it slashed.
            At(lift - 2);
            var before = BaseSignerSetPolicy.EjectionsAt(lift - 2);
            Assert.Equal(Slash, before[corrected.Base]);
            Assert.Equal(Slash, before[burned.Base]);

            // The tip whose next block is the lift: the corrected address is no longer ejected; the other still is.
            At(lift - 1);
            var after = BaseSignerSetPolicy.EjectionsAt(lift - 1);
            Assert.DoesNotContain(corrected.Base, after.Keys);
            Assert.Equal(Slash, after[burned.Base]);
        }

        /// <summary>
        /// The same for a slashed address whose last registration or heartbeat has left the window, read back from the block
        /// that slashed it: a corrected slash ejects it only up to its lift; one not corrected stays ejected.
        /// </summary>
        [Fact]
        public void ACorrectedSlashPastItsLastContact_EjectsOnlyUntilItsLift()
        {
            var (corrected, burned) = (_v[1], _v[2]);
            Slashed(burned, Slash);
            FarPast(corrected, burned);
            var row = Bonds().FindById(corrected.Address);
            (row.SlashedAtHeight, row.SlashCorrectedAtHeight) = (Slash, FarTip - 1);
            Bonds().Upsert(row);
            Assert.Equal(FarTip, ValidatorBond.SlashLiftHeight(row));

            // Corrected, not yet lifted: read back from its slashing block, ejected as any slashed address is.
            At(FarTip - 2);
            BaseSignerSetPolicy.ForgetEjections();
            Assert.DoesNotContain(corrected.Address, BaseSignerSetPolicy.SeatContactsV6(FarTip - 2).Keys);
            var before = BaseSignerSetPolicy.EjectionsAt(FarTip - 2);
            Assert.Equal(Slash, before[corrected.Base]);
            Assert.Equal(Slash, before[burned.Base]);

            // The tip whose next block is past the lift: no longer ejected, so no removal of its seat is proposed; the other still is.
            At(FarTip);
            var after = BaseSignerSetPolicy.EjectionsAt(FarTip);
            Assert.DoesNotContain(corrected.Base, after.Keys);
            Assert.Equal(Slash, after[burned.Base]);
            Assert.DoesNotContain(corrected.Base, BaseSignerSetPolicy.EjectedForRemovalAt(FarTip).Keys);
        }
    }
}
