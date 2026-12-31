using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;


namespace VerifiedXCore.Models
{
    public class Block : System.Text.Json.Serialization.IJsonOnDeserialized
    {
		public long Height { get; set; }
		public string ChainRefId { get; set; }
		public long Timestamp { get; set; }
		public string Hash { get; set; }
		public string PrevHash { get; set; }
		public string MerkleRoot { get; set; }
		public string StateRoot { get; set; }
		public string Validator { get; set; }
		public string ValidatorSignature { get; set; }
		public string ValidatorAnswer { get; set; }
		public decimal TotalReward { get; set; }
		public int TotalValidators { get; set; }
		public decimal TotalAmount { get; set; }
		public int Version { get; set; }
		public int NumOfTx { get; set; }
		public long Size { get; set; }
		public int BCraftTime { get; set; }
		public string AdjudicatorSignature { get; set; }

		/// <summary>Optional caster quorum certificate; not included in <see cref="GetBlockHash"/>.</summary>
		public ConsensusCertificate? ConsensusCertificate { get; set; }

		// The verifier trims text and proof fields on the attestations it counts. A priority
		// check runs alongside validation, so give it its own entries. Witnesses are read only.
		internal Block ForCertificateCheck()
		{
			var copy = (Block)MemberwiseClone();
			copy.ConsensusCertificate = copy.ConsensusCertificate?.CopyForCheck();
			return copy;
		}

		/// <summary>The ratified election or rotation record this block is the first block under (VreeElection); not included in
		/// <see cref="GetBlockHash"/>. Left out of the JSON when null, so every other block serializes as it always did.</summary>
		[Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
		public CasterMembershipRecord? MembershipRecord { get; set; }

		/// <summary>
		/// From Globals.VrfMixHeight: the producer's VRF proof over its height's seed, hex (BlockVrf). In
		/// <see cref="GetBlockHash"/> from that height; left out of the JSON when null, so every older block serializes as
		/// it always did.
		/// </summary>
		[Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
		public string? VrfProof { get; set; }

		/// <summary>
		/// From Globals.MembershipChainHeight: the promotion, demotion, departure and hold records this block carries, in
		/// sequence order. They take effect from the next block (MembershipChain). In <see cref="GetBlockHash"/> with their
		/// signatures, so a copy with a record left out, added or re-signed is another block. Left out of the JSON when
		/// null, so every other block serializes as it always did.
		/// </summary>
		[Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
		[System.Text.Json.Serialization.JsonConverter(typeof(VerifiedXCore.Utilities.PeerReplyLimits.BlockMembershipRun))]
		[VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.Committee)]
		public List<CasterMembershipRecord>? MembershipRun { get; set; }

		/// <summary>From Globals.VrfMixHeight: the running mix of the chain's VRF outputs up to this block, hex (BlockVrf).</summary>
		[Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
		public string? VrfMix { get; set; }

		[System.Text.Json.Serialization.JsonConverter(typeof(VerifiedXCore.Utilities.PeerReplyLimits.BlockTransactionList))]
		[VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.BlockTransactions)]
		public IList<Transaction> Transactions { get; set; }
		//Methods
		public void Build()
		{
            Version = BlockVersionUtility.GetBlockVersion(Height); //have this version increase if invalid/malformed block is submitted to auto branch and avoid need for fork.
            NumOfTx = Transactions.Count;
            TotalAmount = GetTotalAmount();
            TotalReward = Globals.LastBlock.Height != -1 ? GetTotalFees() : 0M;
            MerkleRoot = MerkleRootOf(Height, Transactions)!;
            PrevHash = GetPreviousHash(); //This is done because chain starting there won't be a previous hash. 
            Hash = GetBlockHash();
            StateRoot = GetStateRoot();
		}
		public void Rebuild(Block block)
        {
			Version = BlockVersionUtility.GetBlockVersion(Height);  //have this version increase if invalid/malformed block is submitted to auto branch and avoid need for fork.
			NumOfTx = Transactions.Count;
			TotalAmount = GetTotalAmount();
			TotalReward = GetTotalFees();
			MerkleRoot = MerkleRootOf(Height, Transactions)!;
			PrevHash = Globals.LastBlock.Hash;
			Hash = GetBlockHash();
			StateRoot = GetStateRoot();
		}

		public string GetPreviousHash()
		{
			if (Globals.LastBlock.Height == -1)
				return "Genesis Block";

			if(Globals.LastBlock.Height + 1 == Height)
				return Globals.LastBlock.Hash;

			if(Globals.NetworkBlockQueue.Count() > 0)
			{
                if (Globals.NetworkBlockQueue.TryGetValue(Height - 1, out var block))
                {
                    return block.Hash;
                }
            }

			return "0";
        }
		public int NumberOfTransactions
		{
			get { return Transactions.Count(); }
		}
		private decimal GetTotalFees()
		{
			var totFee = Transactions.AsEnumerable().Sum(x => x.Fee);
			return totFee;
		}
		public static LiteDB.ILiteCollection<Block> GetBlocks()
		{
			var block = DbContext.DB.GetCollection<Block>(DbContext.RSRV_BLOCKS);
			return block;
		}
		private decimal GetTotalAmount()
		{
			var totalAmount = Transactions.AsEnumerable().Sum(x => x.Amount);
			return totalAmount;
		}
		public string GetBlockHash()
		{
			if (Height >= Globals.BlockHashV2Height) return HashingService.GenerateHash(PreimageV2());
			var strSum = Version + PrevHash + MerkleRoot + Timestamp + NumOfTx + Validator + TotalValidators.ToString() + ValidatorAnswer + ChainRefId;
			// From the VRF height the producer's proof and the mix are the block's: a copy with either changed or left out
			// is another block.
			if (Height >= Globals.VrfMixHeight)
				strSum += "|vrf|" + (VrfProof ?? "") + "|" + (VrfMix ?? "");
			// From the membership chain height the records a block carries are the block's, signatures included. A block that
			// carries none hashes as it always did.
			if (Height >= Globals.MembershipChainHeight && MembershipRun is { Count: > 0 } run)
				strSum += "|mrun|" + MembershipRunDigest(run);
			var hash = HashingService.GenerateHash(strSum);
			return hash;
		}

		/// <summary>
		/// The text a block's hash is taken over from Globals.BlockHashV2Height: a tag, then each field written with its length
		/// (<see cref="Field"/>), so no two blocks whose fields differ have the same text. The height is in it; the VRF proof and
		/// mix from Globals.VrfMixHeight, and the run of membership records it carries, each record and signature by its
		/// length too (<see cref="MembershipRunDigestV2"/>). It covers what the block store keeps of a block: the store reads
		/// an empty text back as none and none (where a field starts empty) as empty, so the two are one field here, and a
		/// block read back from the store has the hash it was made with.
		/// </summary>
		internal string PreimageV2()
		{
			var sb = new System.Text.StringBuilder("VFXBLOCK2;");
			Field(sb, Height.ToString(System.Globalization.CultureInfo.InvariantCulture));
			Field(sb, Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
			Field(sb, PrevHash);
			Field(sb, MerkleRoot);
			Field(sb, Timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
			Field(sb, NumOfTx.ToString(System.Globalization.CultureInfo.InvariantCulture));
			Field(sb, Validator);
			Field(sb, TotalValidators.ToString(System.Globalization.CultureInfo.InvariantCulture));
			Field(sb, ValidatorAnswer);
			Field(sb, ChainRefId);
			if (Height >= Globals.VrfMixHeight) { Field(sb, VrfProof); Field(sb, VrfMix); }
			Field(sb, Height >= Globals.MembershipChainHeight && MembershipRun is { Count: > 0 } run ? MembershipRunDigestV2(run) : null);
			return sb.ToString();
		}

		/// <summary>
		/// A field as the version-2 block hash takes it: "-;" for none or empty text (which the block store does not tell
		/// apart), else its length, ":", the text and ";".
		/// </summary>
		internal static void Field(System.Text.StringBuilder sb, string? value)
		{
			if (string.IsNullOrEmpty(value)) { sb.Append("-;"); return; }
			sb.Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';');
		}

		/// <summary>
		/// The digest of a carried run as the version-2 block hash covers it: the number of records, then each record's
		/// sequence, hash, number of signatures and each signer and signature, every one written with its length. No
		/// signature list counts as an empty one, as the block store reads it back.
		/// </summary>
		public static string MembershipRunDigestV2(IReadOnlyList<CasterMembershipRecord?> run)
		{
			var sb = new System.Text.StringBuilder();
			Field(sb, run.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
			foreach (var r in run)
			{
				if (r == null) { Field(sb, null); continue; }
				Field(sb, r.RecordSeq.ToString(System.Globalization.CultureInfo.InvariantCulture));
				Field(sb, r.RecordHash);
				var signatures = r.Signatures;
				Field(sb, (signatures?.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
				foreach (var s in signatures ?? new List<RecordSignature>())
				{
					Field(sb, s?.SignerAddress);
					Field(sb, s?.Signature);
				}
			}
			using var sha = System.Security.Cryptography.SHA256.Create();
			return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
		}

		/// <summary>The digest of a carried run of records as the block hash covers it: each record's sequence, hash and signatures, in order.</summary>
		public static string MembershipRunDigest(IEnumerable<CasterMembershipRecord?> run)
		{
			var text = string.Join(";", run.Select(r => r == null ? "null" :
				$"{r.RecordSeq}:{r.RecordHash}:{string.Join(",", (r.Signatures ?? new List<RecordSignature>()).Select(s => $"{s?.SignerAddress}={s?.Signature}"))}"));
			using var sha = System.Security.Cryptography.SHA256.Create();
			return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
		}
		public string GetStateRoot()
		{
			try
			{
                var strSum = Hash.Substring(0, 6) + PrevHash.Substring(0, 6) + MerkleRoot.Substring(0, 6) + Timestamp;
                var hash = HashingService.GenerateHash(strSum);
                return hash;
            }
			
			catch (Exception ex)
			{
				return "";
			}
		}
		/// <summary>
		/// Sets <see cref="StateRoot"/> to the value of the block's own fields (<see cref="GetStateRoot"/>, as Build sets it),
		/// whatever the copy it was read from carries: the block's hash does not cover the field. Called before a block is
		/// stored and before its state is applied, so the block store and the rows a block writes hold only that value.
		/// </summary>
		public void SetOwnStateRoot() => StateRoot = GetStateRoot();

		/// <summary>
		/// Before a block is stored: each text its hash does not cover and no rule reads is set to what a producer puts there,
		/// so the store keeps none of a longer one a copy carried. The state root is the block's own; no rule reads the
		/// adjudicator signature from version 4; the producer's signature is in its one spelling, and the certificate names this
		/// block; the VRF fields are the block's from Globals.VrfMixHeight and empty below it; a
		/// reward or genesis transaction is not signed, and holds no signature or, below Globals.TransactionsAsWrittenHeight, the
		/// fixed text it was built with.
		/// </summary>
		public void SetTextsOutsideTheHash()
		{
			SetOwnStateRoot();
			if (Version >= 4) AdjudicatorSignature = null!;
			if (!BlockVrf.Active(Height)) { VrfProof = null; VrfMix = null; }
			if (!string.IsNullOrEmpty(ValidatorSignature)) ValidatorSignature = SignatureSpelling.NodeForm(ValidatorSignature);
			if (ConsensusCertificate is { } certificate)
				(certificate.BlockHash, certificate.WinnerAddress, certificate.PrevHash) = (Hash, Validator, PrevHash);
			foreach (var tx in Transactions)
			{
				if (IsUnsigned(tx) && (tx.Signature != "COINBASE_TX" || Height >= Globals.TransactionsAsWrittenHeight))
					tx.Signature = null!;
			}
		}

		/// <summary>A reward or genesis transaction: nobody signs it, and what its signature field holds is no part of the block.</summary>
		private static bool IsUnsigned(Transaction tx) => LedgerIntegrityRules.IsCoinbase(tx) || tx.FromAddress == "rbx_genesis_transaction";

		/// <summary>
		/// NEW-25: the merkle root of the transactions of a block at <paramref name="height"/> (as Build computes it). From
		/// Globals.TransactionsAsWrittenHeight a block commits to its transactions as they are written: a leaf is the hash of the
		/// whole transaction (<see cref="TransactionLeaf"/>). Below it a leaf is the transaction's own hash. The height is asked
		/// for, not read from a block, because the same transactions have another root on the other side of it. From the height
		/// transactions of which one has no leaf have no root (null), which fits no block (<see cref="HasItsRoot"/>).
		/// </summary>
		public static string? MerkleRootOf(long height, IEnumerable<Transaction> transactions)
		{
			var leaves = transactions.Select(tx => height >= Globals.TransactionsAsWrittenHeight ? TransactionLeaf(tx) : tx.Hash).ToArray();
			return height >= Globals.TransactionsAsWrittenHeight && leaves.Contains(null) ? null : MerkleService.CreateMerkleRoot(leaves!);
		}

		/// <summary>
		/// Whether this block's merkle root is the one its transactions give. A block without one never has it, whatever root it names.
		/// From Globals.TransactionsAsWrittenHeight the block also carries as many transactions as it states (<see cref="NumOfTx"/>, which its
		/// hash covers): the tree takes its last leaf twice where their number is odd, so the root alone does not give the number.
		/// </summary>
		public bool HasItsRoot() => HasTheRoot(MerkleRootOf(Height, Transactions));

		/// <summary><see cref="HasItsRoot"/>, where the root its transactions give is worked out already.</summary>
		internal bool HasTheRoot(string? root) => (Height < Globals.TransactionsAsWrittenHeight || NumOfTx == Transactions.Count)
			&& root != null && root == MerkleRoot;

		/// <summary>
		/// A transaction's leaf from Globals.TransactionsAsWrittenHeight: SHA-256 over <see cref="TransactionText"/>, lower-case hex.
		/// The text goes in as its UTF-16 units, low byte first. A transaction has no leaf (null) when one of its texts holds half
		/// of a surrogate pair, which UTF-8 cannot write (a store or a relay gives back another text), or when its hash is missing or
		/// not hex; below that height the tree throws on such a hash. One without a leaf is not admitted to a pool either
		/// (TransactionValidatorService), so no producer builds a block over it.
		/// </summary>
		internal static string? TransactionLeaf(Transaction? tx)
		{
			if (string.IsNullOrEmpty(tx?.Hash) || tx.Hash.Length % 2 != 0 || !tx.Hash.All(Uri.IsHexDigit)) return null;
			var text = TransactionText(tx);
			var bytes = new byte[text.Length * 2];
			for (var i = 0; i < text.Length; i++)
			{
				if (char.IsSurrogate(text[i]) && !(char.IsHighSurrogate(text[i]) ? i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) : i > 0 && char.IsHighSurrogate(text[i - 1])))
					return null;
				(bytes[2 * i], bytes[2 * i + 1]) = ((byte)text[i], (byte)(text[i] >> 8));
			}
			return HashingService.BytesToHex(System.Security.Cryptography.SHA256.HashData(bytes));
		}

		/// <summary>
		/// A transaction as a block commits to it: a tag, then its hash and each field written with its length (<see cref="Field"/>),
		/// so no two transactions whose fields differ have the same text. It covers what the block store and every relay give
		/// back: none and empty text are one, and an amount has one spelling, as the places of a decimal are not kept everywhere.
		/// Left out are the fields a node writes itself and the signature of a transaction nobody signs. Transactions with one text
		/// are made one before a node judges them (<see cref="SetFieldsOutsideTheRoot(long, Transaction)"/>).
		/// </summary>
		internal static string TransactionText(Transaction tx)
		{
			var invariant = System.Globalization.CultureInfo.InvariantCulture;
			var sb = new System.Text.StringBuilder("VFXBLOCKTX1;");
			Field(sb, tx.Hash);
			Field(sb, tx.Timestamp.ToString(invariant));
			Field(sb, tx.FromAddress);
			Field(sb, tx.ToAddress);
			Field(sb, InTheRoot(tx.Amount).ToString(invariant));
			Field(sb, InTheRoot(tx.Fee).ToString(invariant));
			Field(sb, tx.Nonce.ToString(invariant));
			Field(sb, ((int)tx.TransactionType).ToString(invariant));
			Field(sb, tx.Data);
			Field(sb, tx.UnlockTime?.ToString(invariant));
			Field(sb, IsUnsigned(tx) ? null : tx.Signature);
			return sb.ToString();
		}

		/// <summary>An amount as a transaction's text has it: one spelling for each value, all its places kept.</summary>
		private static decimal InTheRoot(decimal value) => value == 0M ? 0.0M : LedgerIntegrityRules.CanonicalDecimal(value);

		/// <summary>
		/// From Globals.TransactionsAsWrittenHeight: sets a transaction in a block to the one form the root stands for, so whatever
		/// <see cref="TransactionText"/> takes as one is one. The fields a node writes itself get their plain value: the block's height,
		/// and no id, rating or status. An empty text is none, as the block store gives it back, and so is the signature of a
		/// transaction nobody signs. An amount and a fee have the root's spelling. A relayed copy can carry any of them otherwise,
		/// and the size a transaction is judged by is measured with them. The spelling its sender signed is the root's in every
		/// block that is valid (LedgerIntegrityRules.CanonicalAmountAndFee, from a height that is never above this one), or its hash
		/// does not cover it; a genesis payment keeps its own, which is compared with its hash. Done as a block is read from
		/// JSON, before its transactions are judged or applied (LedgerIntegrityRules.NormalizeTransactionHeights), as a
		/// producer builds a block and as one is stored.
		/// </summary>
		internal static void SetFieldsOutsideTheRoot(long height, Transaction tx)
		{
			if (height < Globals.TransactionsAsWrittenHeight) return;
			tx.Height = height;
			tx.Id = null!;
			tx.TransactionRating = null;
			tx.TransactionStatus = null;
			if (tx.FromAddress == "") tx.FromAddress = null!;
			if (tx.ToAddress == "") tx.ToAddress = null!;
			if (tx.DataLength == 0) tx.Data = null;
			if (tx.Signature == "" || IsUnsigned(tx)) tx.Signature = null!;
			if (tx.FromAddress != "rbx_genesis_transaction") (tx.Amount, tx.Fee) = (InTheRoot(tx.Amount), InTheRoot(tx.Fee));
		}

		/// <summary>
		/// A block read from JSON, a peer's by whatever way it comes, has its transactions in the form its root stands for before
		/// anything measures or judges it. Both readers of JSON call this.
		/// </summary>
		private void SetFieldsOutsideTheRoot()
		{
			foreach (var tx in Transactions ?? Array.Empty<Transaction>())
				if (tx != null) SetFieldsOutsideTheRoot(Height, tx);
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnRead(System.Runtime.Serialization.StreamingContext context) => SetFieldsOutsideTheRoot();

		void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => SetFieldsOutsideTheRoot();
	}
}
