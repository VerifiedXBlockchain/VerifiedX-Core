namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        internal sealed partial class ReportOpenRows
        {
            // Group only the report's held references, never another copy of the payments.
            private sealed class HeldPayment
            {
                public readonly Dictionary<string, bool> Answers = new(StringComparer.Ordinal);
                public readonly HashSet<string> Pending = new(StringComparer.Ordinal);

                public void Changed()
                {
                    Pending.UnionWith(Answers.Keys);
                    Answers.Clear();
                }
            }

            private Dictionary<string, HeldPayment>? _byPayment;
            private readonly Dictionary<string, string> _paymentOf = new(StringComparer.Ordinal);

            private void RememberOwner(VaultWithdrawalRow row)
            {
                if (_byPayment == null) return;
                var id = VaultKeyOf(_db, VaultPaymentRow.IdOf(row.HeldForTxid ?? "", row.SmartContractUID));
                if (!_byPayment.TryGetValue(id, out var group)) _byPayment[id] = group = new HeldPayment();
                _paymentOf[row.Ref] = id;
                group.Pending.Add(row.Ref);
            }

            private void ForgetOwner(string reference)
            {
                if (_byPayment == null || !_paymentOf.Remove(reference, out var id)) return;
                var group = _byPayment[id];
                group.Answers.Remove(reference);
                group.Pending.Remove(reference);
                if (group.Pending.Count == 0 && group.Answers.Count == 0) _byPayment.Remove(id);
            }

            internal bool HasOwnPayment(VaultWithdrawalRow row, Func<VaultWithdrawalRow, VaultPaymentRow?>? read = null)
            {
                if (row.State != VaultWithdrawalState.Held) return false;
                if (_byPayment == null)
                {
                    EnsureRead(); // dropped, what was held before says nothing
                    _byPayment = new(StringComparer.Ordinal);
                    foreach (var held in _held.Values) RememberOwner(held);
                }
                if (!_paymentOf.TryGetValue(row.Ref, out var id)) return ItsPaymentIsKept(row, _vfxHeight, _db);
                var group = _byPayment[id];
                if (group.Answers.TryGetValue(row.Ref, out var paid)) return paid;
                var payment = read == null ? BtcAttestStore.Payment(row.HeldForTxid ?? "", row.SmartContractUID, _db) : read(row);
                foreach (var reference in group.Pending)
                    group.Answers[reference] = IsKeptFor(_held[reference], payment, _vfxHeight, _db);
                group.Pending.Clear();
                return group.Answers[row.Ref];
            }

            internal void ChangedPayment(string id)
            {
                if (_byPayment != null && _byPayment.TryGetValue(VaultKeyOf(_db, id), out var group))
                    group.Changed();
            }

            // All payments of this report extend waits to the same height. After one
            // extension that row leaves the search for the rest of the report.
            private Dictionary<string, FixedByAmount>? _extendable;

            private void RememberWait(VaultWithdrawalRow row)
            {
                if (_extendable == null || string.IsNullOrEmpty(row.DestinationScriptHex)
                    || !(row.HeldUntilVfxHeight < _vfxHeight + BtcAttestRules.HeldForBookingBlocks)) return;
                if (!_extendable.TryGetValue(row.DestinationScriptHex, out var amounts))
                    _extendable[row.DestinationScriptHex] = amounts = new FixedByAmount(_vfxHeight, booking: true, byWait: true);
                amounts.Add(row);
            }

            /// <summary>The held rows the payment pays whose wait it lengthens, at most <paramref name="most"/>: at each address and amount it pays in turn those whose wait ends first.</summary>
            internal List<VaultWithdrawalRow> WaitsPaidBy(VaultPaymentRow payment, int most = int.MaxValue)
            {
                EnsureRead();
                if (_extendable == null)
                {
                    _extendable = new(StringComparer.OrdinalIgnoreCase);
                    foreach (var row in _held.Values) RememberWait(row);
                }

                var paid = new List<VaultWithdrawalRow>();
                var outputs = PaymentOutputs.Of(payment.Outputs, payment.InputSats);
                foreach (var script in outputs.Destinations)
                {
                    if (!_extendable.TryGetValue(script, out var amounts)) continue;
                    foreach (var (amount, index) in outputs.AmountsTo(script))
                        while (paid.Count < most && amounts.OldestAccepting(amount, payment.Outputs[index].Sats) is { } reference)
                        {
                            var row = _held[reference];
                            // The amount and least share fit. An output to the vault's own keys
                            // cannot pay any withdrawal at this destination.
                            if (PaysOwnVault(row, script, _vfxHeight, _db)) break;
                            amounts.Remove(reference);
                            paid.Add(row);
                        }
                }
                paid.Sort((a, b) => string.CompareOrdinal(a.Ref, b.Ref));
                return paid;
            }
        }
    }
}
