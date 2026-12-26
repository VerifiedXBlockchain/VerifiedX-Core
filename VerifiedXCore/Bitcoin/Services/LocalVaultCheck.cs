using System;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// What the wallet's pass over the contracts of its own addresses (VBTCService.BackfillLocalVBTCContracts) found of one of them, kept from
    /// one start to the next. Anyone can send contracts to an address, and to tell that one is no vault its code has to be run: without this
    /// each start ran them all again. Kept is either that there is nothing to do for it (it is no vault, or the wallet's record of it is as the
    /// chain has it), or that its code could not be read, and when it is read again.
    ///
    /// It holds for exactly what was looked at (<see cref="DigestOf"/>): with other code, another record (or none any more), once the chain
    /// watches it as a vault, with another build of the node or from the height the vault rule changes at, the contract is looked at again.
    /// It is this node's own and decides nothing but whether this pass runs code.
    /// </summary>
    public sealed class LocalVaultCheck
    {
        /// <summary>SHA-256 of the contract's UID.</summary>
        public string Id { get; set; } = "";
        /// <summary><see cref="DigestOf"/> what was looked at.</summary>
        public string Of { get; set; } = "";
        /// <summary>How many reads in a row failed; 0: nothing to do.</summary>
        public int Failed { get; set; }
        /// <summary>When code that could not be read is read again (Unix time).</summary>
        public long AgainAt { get; set; }

        /// <summary>
        /// How long a failed read is kept: doubled with each one in a row, up to a week. A fault of this node passes, and must not hide a vault
        /// for long; code that is too much to read fails each time, and costs that each time. Who asks for the pass does not wait for more
        /// than the first of them.
        /// </summary>
        internal const long FirstWaitSeconds = 60, LongestWaitSeconds = 7 * 86_400;
        private static long WaitAfter(int failed) => Math.Min(FirstWaitSeconds << (failed - 1), LongestWaitSeconds);

        /// <summary>The wall clock the waits go by. (Tests move it.)</summary>
        internal static Func<long> Now = () => TimeUtil.GetTime();

        /// <summary>This build of the node. (Globals.CLIVersion names the day too, so it would end every answer overnight.)</summary>
        internal static string Build = typeof(LocalVaultCheck).Assembly.ManifestModule.ModuleVersionId.ToString();

        private static ILiteCollection<LocalVaultCheck> Rows() => DbContext.DB_vBTC.GetCollection<LocalVaultCheck>(DbContext.RSRV_VBTC_V2_LOCAL_CHECKS);

        private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        /// <summary>
        /// What the answer for a contract comes from: this build of the node, the rule it reads by, whether the chain watches it as a vault,
        /// the code, and the wallet's record.
        /// </summary>
        internal static string DigestOf(string? code, VBTCContractV2? record, bool watched) => Hash(string.Join("|", Build,
            VBTCService.RuleHeight >= Globals.PathAuditRulesHeight, watched, Hash(code ?? ""), Hash(TextOf(record))));

        /// <summary>The record without what this node writes in it as time goes by, which is nothing the pass looks at.</summary>
        private static string TextOf(VBTCContractV2? record)
        {
            if (record == null) return "";
            var fields = JObject.FromObject(record);
            fields.Remove(nameof(VBTCContractV2.Balance));
            fields.Remove(nameof(VBTCContractV2.LastValidatorActivityBlock));
            return fields.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// <summary>
        /// Whether there is nothing to do now for the contract, looked at as <paramref name="of"/>. <paramref name="failed"/>: because its code
        /// could not be read, and it is too early to read it again. <paramref name="asked"/>: a request asks.
        /// </summary>
        internal static bool Stands(string scUid, string of, bool asked, out bool failed)
        {
            failed = false;
            try
            {
                var kept = Rows().FindById(Hash(scUid));
                if (kept == null || kept.Of != of) return false;
                if (kept.Failed == 0) return true;
                // (More left than the whole wait comes of a clock that was set back.)
                var (whole, wait) = (WaitAfter(kept.Failed), asked ? FirstWaitSeconds : WaitAfter(kept.Failed));
                var left = kept.AgainAt - whole + wait - Now();
                return failed = left > 0 && left <= wait;
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"What was found of contract {scUid} could not be read: {ex.Message}", "LocalVaultCheck.Stands()"); return false; }
        }

        /// <summary>Keeps that there is nothing to do for the contract (<paramref name="settled"/>), or that its code could not be read.</summary>
        internal static void Keep(string scUid, string of, bool settled)
        {
            try
            {
                var id = Hash(scUid);
                var failed = settled ? 0 : Rows().FindById(id) is { } before && before.Of == of ? Math.Min(before.Failed + 1, 30) : 1;
                Rows().Upsert(new LocalVaultCheck
                {
                    Id = id, Of = of, Failed = failed,
                    AgainAt = failed == 0 ? 0 : Now() + WaitAfter(failed),
                });
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"What was found of contract {scUid} was not kept: {ex.Message}", "LocalVaultCheck.Keep()"); } // it is looked at again
        }
    }
}
