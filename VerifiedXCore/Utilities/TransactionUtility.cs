using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Models;

namespace VerifiedXCore.Utilities
{
    public class TransactionUtility
    {
        public static (bool, bool, string, string, JArray?) GetSCTXFunctionAndUID(Transaction tx)
        {
            string scUID = "";
            string function = "";
            bool skip = false;
            JToken? scData = null;
            JArray? scDataArray = null;
            try
            {
                scDataArray = TextReads.DeserializeArray(tx.Data!);
                scData = scDataArray[0];

                function = (string?)scData["Function"];
                scUID = (string?)scData["ContractUID"];
                skip = true;
            }
            catch (Exception ex) when (!Data.StateData.IsOutOfMemory(ex)) { } // that one is this node's own: it says nothing of the text

            try
            {
                if (!skip)
                {
                    var jobj = TextReads.ObjectParse(tx.Data!);
                    scUID = jobj["ContractUID"]?.ToObject<string?>();
                    function = jobj["Function"]?.ToObject<string?>();
                    if (function == "TransferCoinMulti()")
                        scUID = "NA"; // this is so the process tx mempool doesn't fail.
                }
            }
            catch (Exception ex) when (!Data.StateData.IsOutOfMemory(ex)) { }

            if(!string.IsNullOrEmpty(scUID) && !string.IsNullOrEmpty(function))
            {
                return (true, skip, scUID, function, scDataArray);
            }

            return (false, skip, "FAIL", "FAIL", scDataArray);
        }

        /// <summary>
        /// What <see cref="GetSCTXFunctionAndUID"/> and the Data object of a transaction read, kept for one pass over a
        /// block: a check that compares each transaction with its sender's others reads every Data once, not once per
        /// pair. Both are pure readings of the transaction's own Data, so a kept reading is the reading.
        /// </summary>
        internal sealed class ScDataOnce
        {
            private readonly Dictionary<Transaction, (bool, bool, string, string, JArray?)> _info = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<Transaction, JObject> _object = new(ReferenceEqualityComparer.Instance);

            /// <summary>How many times a transaction's Data was parsed.</summary>
            public int Reads { get; private set; }

            public (bool, bool, string, string, JArray?) Info(Transaction tx)
            {
                if (!_info.TryGetValue(tx, out var known))
                {
                    Reads++;
                    _info[tx] = known = GetSCTXFunctionAndUID(tx);
                }
                return known;
            }

            /// <summary><c>JObject.Parse(tx.Data)</c>; a Data that does not parse throws each time, as the parse does.</summary>
            public JObject Object(Transaction tx)
            {
                if (!_object.TryGetValue(tx, out var known))
                {
                    Reads++;
                    _object[tx] = known = TextReads.ObjectParse(tx.Data);
                }
                return known;
            }
        }
    }
}
