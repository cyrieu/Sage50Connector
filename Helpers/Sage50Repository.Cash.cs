using Sage.Peachtree.API;
using Sage50Connector.Models.Rutter;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Sage50Connector.Helpers
{
    public partial class Sage50Repository
    {
        public List<RefundBody> GetCustomerRefunds(
            string companyName, string updatedAt, string updatedBefore, bool includeMissingTimestamps)
        {
            return ReadTransactions<CustomerPayment, RefundBody>(
                "CUSTOMER_REFUNDS", companyName, updatedAt, updatedBefore, includeMissingTimestamps,
                customers: true, inventoryItems: false,
                load: LoadCustomerRefunds,
                map: (refund, company, index) => new RefundBody
                {
                    CustomerID = index.Resolve(refund.CustomerReference),
                    PartyGuid = ReferenceIndex.GuidOf(refund.CustomerReference),
                    AccountGuid = ReferenceIndex.GuidOf(refund.AccountReference),
                    AmountRemaining = refund.AmountRemaining,
                    Lines = MapCashLines(refund.CustomerPaymentLines, "customerRefund", index),
                },
                relatedChanges: (company, refunds) =>
                {
                    var receipts = company.Factories.ReceiptFactory.List();
                    return RefundSettlementChanges(refunds, receipts, () => receipts.Load(),
                        receipt => UsedLines(receipt.ApplyToInvoiceLines).Select(line => line.InvoiceReference));
                });
        }

        public List<RefundBody> GetVendorRefunds(
            string companyName, string updatedAt, string updatedBefore, bool includeMissingTimestamps)
        {
            return ReadTransactions<VendorReceipt, RefundBody>(
                "EXPENSE_REFUNDS", companyName, updatedAt, updatedBefore, includeMissingTimestamps,
                customers: false, inventoryItems: false,
                load: LoadVendorRefunds,
                map: (refund, company, index) => new RefundBody
                {
                    VendorID = index.Resolve(refund.VendorReference),
                    PartyGuid = ReferenceIndex.GuidOf(refund.VendorReference),
                    AccountGuid = ReferenceIndex.GuidOf(refund.AccountReference),
                    AmountRemaining = refund.AmountRemaining,
                    Lines = MapCashLines(refund.VendorReceiptLines, "vendorRefund", index),
                },
                relatedChanges: (company, refunds) =>
                {
                    var payments = company.Factories.PaymentFactory.List();
                    return RefundSettlementChanges(refunds, payments, () => payments.Load(),
                        payment => UsedLines(payment.ApplyToInvoiceLines).Select(line => line.InvoiceReference));
                });
        }

        private static IEnumerable<CustomerPayment> LoadCustomerRefunds(Company company)
        {
            var list = company.Factories.CustomerPaymentFactory.List();
            list.Load();
            return list.ToList();
        }

        private static IEnumerable<VendorReceipt> LoadVendorRefunds(Company company)
        {
            var list = company.Factories.VendorReceiptFactory.List();
            list.Load();
            return list.ToList();
        }

        // Sage may report a refund as an invoice reference and does not update
        // the refund's own LastSavedAt when a separate receipt or payment clears it.
        private static HashSet<string> RefundIds(IEnumerable<Transaction> refunds)
        {
            return new HashSet<string>(refunds.Select(refund => ReferenceIndex.GuidOf(refund.Key))
                .Where(id => id != null));
        }

        private static IReadOnlyDictionary<string, DateTime> RefundSettlementChanges<TSettlement>(
            IEnumerable<Transaction> refunds, IEnumerable<TSettlement> settlements,
            Action loadSettlements, Func<TSettlement, IEnumerable<EntityReference>> references)
            where TSettlement : Transaction
        {
            var refundIds = RefundIds(refunds);
            var changed = new Dictionary<string, DateTime>();
            if (refundIds.Count == 0) return changed;

            loadSettlements();
            foreach (var settlement in settlements)
            {
                DateTime? modified = settlement.LastSavedAt;
                if (!HasTimestamp(modified)) continue;
                foreach (var reference in references(settlement))
                {
                    string id = ReferenceIndex.GuidOf(reference);
                    if (refundIds.Contains(id) && (!changed.TryGetValue(id, out DateTime latest) || modified.Value > latest))
                    {
                        changed[id] = modified.Value;
                    }
                }
            }
            return changed;
        }

        private static List<CashLineBody> MapCashLines(
            IEnumerable<TransactionLine> lines, string lineType, ReferenceIndex index)
        {
            return UsedLines(lines).Select(line =>
            {
                var mapped = MakeBaseLine<CashLineBody>(line, lineType, null, index);
                mapped.AccountGuid = ReferenceIndex.GuidOf(line.AccountReference);
                return mapped;
            }).ToList();
        }

        private sealed class PrepaymentApplications
        {
            private readonly Dictionary<string, List<PrepaymentApplicationBody>> byAdvance;
            private readonly string documentType;
            private readonly string advanceType;
            private readonly Dictionary<string, DateTime> mostRecentChange = new Dictionary<string, DateTime>();

            public PrepaymentApplications(IEnumerable<string> advanceGuids, Type document, Type advance)
            {
                byAdvance = advanceGuids.Where(guid => guid != null).Distinct().ToDictionary(
                    guid => guid, guid => new List<PrepaymentApplicationBody>());
                documentType = document.Name;
                advanceType = advance.Name;
            }

            public bool HasAdvances => byAdvance.Count > 0;

            public bool IsAdvance(EntityReference reference)
            {
                string guid = ReferenceIndex.GuidOf(reference);
                return guid != null && byAdvance.ContainsKey(guid);
            }

            public bool InWindow(Transaction advance, string guid, DateTime? after, DateTime? before, bool includeMissingTimestamps)
            {
                if (guid == null) return false;
                DateTime? updated = advance.LastSavedAt;
                if (mostRecentChange.TryGetValue(guid, out DateTime mixedSettlementUpdated)
                    && (!HasTimestamp(updated) || mixedSettlementUpdated > updated))
                {
                    updated = mixedSettlementUpdated;
                }
                return InModifiedWindow(updated, after, before, includeMissingTimestamps);
            }

            public bool IsNonCashSettlement(Transaction settlement, IEnumerable<EntityReference> references,
                Lazy<HashSet<string>> refundIds)
            {
                return settlement.Amount == 0
                    && references.Any(reference => IsAdvance(reference) || refundIds.Value.Contains(ReferenceIndex.GuidOf(reference)));
            }

            public List<PrepaymentApplicationBody> For(string guid)
            {
                return byAdvance[guid];
            }

            public string ReferenceType(EntityReference reference)
            {
                string guid = ReferenceIndex.GuidOf(reference);
                return guid == null ? null
                    : byAdvance.ContainsKey(guid) ? advanceType
                    : reference.SpecializedType?.Name;
            }

            public PrepaymentApplicationLineBody Map(
                TransactionLine line, EntityReference reference, decimal paid, decimal discount)
            {
                return new PrepaymentApplicationLineBody
                {
                    ID = ReferenceIndex.GuidOf(line.Key),
                    TransactionGuid = ReferenceIndex.GuidOf(reference),
                    TransactionType = ReferenceType(reference),
                    AmountPaid = paid,
                    DiscountAmount = discount,
                };
            }

            public void Add(Transaction settlement, List<PrepaymentApplicationLineBody> lines)
            {
                var sources = lines.Where(line => line.TransactionGuid != null
                    && byAdvance.ContainsKey(line.TransactionGuid)).GroupBy(line => line.TransactionGuid);
                foreach (var source in sources)
                {
                    DateTime? changed = settlement.LastSavedAt;
                    if (HasTimestamp(changed)
                        && (!mostRecentChange.TryGetValue(source.Key, out DateTime latest) || changed.Value > latest))
                    {
                        mostRecentChange[source.Key] = changed.Value;
                    }
                    if (!settlement.IsPosted) continue;
                    decimal applied = -source.Sum(line => line.AmountPaid);
                    var targets = lines.Where(line => line.TransactionType == documentType
                        && line.TransactionGuid != null && line.AmountPaid > 0).ToList();
                    // An untyped positive line may be another target. Keep the
                    // settlement evidence but don't assign its amount to an invoice.
                    bool hasOtherTargets = lines.Any(line => line.AmountPaid > 0 && !targets.Contains(line));
                    // A single target identifies the allocation even when the settlement
                    // also includes cash. Multiple targets need an unambiguous single
                    // funding source before their individual allocations can be reported.
                    bool fullyFundedByThisAdvance = applied > 0 && settlement.Amount == 0
                        && targets.Sum(line => line.AmountPaid) == applied
                        && lines.All(line => line.TransactionGuid == source.Key
                            || targets.Contains(line) || line.AmountPaid == 0);
                    var details = lines.Select(line => new PrepaymentApplicationLineBody
                    {
                        ID = line.ID,
                        TransactionGuid = line.TransactionGuid,
                        TransactionType = line.TransactionType,
                        AmountPaid = line.AmountPaid,
                        DiscountAmount = line.DiscountAmount,
                        AllocatedAmount = fullyFundedByThisAdvance && targets.Contains(line) ? line.AmountPaid
                            : !hasOtherTargets && targets.Count == 1 && targets[0] == line
                                && applied > 0 && applied <= line.AmountPaid
                                ? (decimal?)applied : null,
                    }).ToList();
                    byAdvance[source.Key].Add(new PrepaymentApplicationBody
                    {
                        SettlementGuid = ReferenceIndex.GuidOf(settlement.Key),
                        Date = DateOnly(settlement.Date),
                        AmountApplied = applied,
                        Lines = details,
                    });
                }
            }
        }
    }
}
