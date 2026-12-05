using Sage.Peachtree.API;
using Sage50Connector.Models.Rutter;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Sage50Connector.Helpers
{
    public partial class Sage50Repository
    {
        public List<CreditMemoBody> GetCustomerCreditMemos(
            string companyName, string updatedAt, string updatedBefore, bool includeMissingTimestamps)
        {
            return ReadTransactions<CustomerCreditMemo, CreditMemoBody>(
                "INVOICE_CREDIT_MEMOS", companyName, updatedAt, updatedBefore, includeMissingTimestamps,
                customers: true, inventoryItems: true,
                load: company =>
                {
                    var list = company.Factories.CustomerCreditMemoFactory.List();
                    list.Load();
                    return list;
                },
                map: (credit, company, index) =>
                {
                    var body = new CreditMemoBody
                    {
                        CustomerID = index.Resolve(credit.CustomerReference),
                        PartyGuid = ReferenceIndex.GuidOf(credit.CustomerReference),
                        AccountGuid = ReferenceIndex.GuidOf(credit.AccountReference),
                        AmountDue = credit.AmountDue,
                        SalesTaxAmount = credit.SalesTaxAmount,
                        FreightAmount = credit.FreightAmount,
                        Memo = credit.InternalNote,
                    };
                    foreach (var line in UsedLines(credit.ApplyToSalesLines))
                    {
                        body.Lines.Add(MakeItemLine<CreditMemoLineBody>(line, "sales",
                            line.Quantity, line.UnitPrice, line.InventoryItemReference, line.JobReference, index));
                    }
                    var invoiceByLine = new Dictionary<Guid, string>();
                    foreach (var line in UsedLines(credit.ApplyToInvoiceLines))
                    {
                        var mapped = MakeItemLine<CreditMemoLineBody>(line, "appliedToInvoice",
                            line.Quantity, line.UnitPrice, line.InventoryItemReference, line.JobReference, index);
                        MapCreditSourceLine(mapped, line.SalesInvoiceLineReference, company, invoiceByLine);
                        body.Lines.Add(mapped);
                    }
                    foreach (var line in UsedLines(credit.WithholdRetainageLines))
                    {
                        body.Lines.Add(MakeBaseLine<CreditMemoLineBody>(line, "retainage", line.JobReference, index));
                    }
                    return body;
                });
        }

        public List<CreditMemoBody> GetVendorCreditMemos(
            string companyName, string updatedAt, string updatedBefore, bool includeMissingTimestamps)
        {
            return ReadTransactions<VendorCreditMemo, CreditMemoBody>(
                "VENDOR_CREDITS", companyName, updatedAt, updatedBefore, includeMissingTimestamps,
                customers: false, inventoryItems: true,
                load: company =>
                {
                    var list = company.Factories.VendorCreditMemoFactory.List();
                    list.Load();
                    return list;
                },
                map: (credit, company, index) =>
                {
                    var body = new CreditMemoBody
                    {
                        VendorID = index.Resolve(credit.VendorReference),
                        PartyGuid = ReferenceIndex.GuidOf(credit.VendorReference),
                        AccountGuid = ReferenceIndex.GuidOf(credit.AccountReference),
                        AmountDue = credit.AmountDue,
                        Memo = credit.InternalNote,
                    };
                    foreach (var line in UsedLines(credit.ApplyToPurchasesLines))
                    {
                        body.Lines.Add(MakeItemLine<CreditMemoLineBody>(line, "purchase",
                            line.Quantity, line.UnitPrice, line.InventoryItemReference, line.JobReference, index));
                    }
                    var invoiceByLine = new Dictionary<Guid, string>();
                    foreach (var line in UsedLines(credit.ApplyToInvoiceLines))
                    {
                        var mapped = MakeItemLine<CreditMemoLineBody>(line, "appliedToBill",
                            line.Quantity, line.UnitPrice, line.InventoryItemReference, line.JobReference, index);
                        MapCreditSourceLine(mapped, line.PurchaseInvoiceLineReference, company, invoiceByLine);
                        body.Lines.Add(mapped);
                    }
                    return body;
                });
        }

        private static IEnumerable<T> UsedLines<T>(IEnumerable<T> lines) where T : TransactionLine
        {
            return (lines ?? Enumerable.Empty<T>()).Where(line => IsRealLine(line));
        }

        private static void MapCreditSourceLine(
            CreditMemoLineBody mapped, EntityReference reference, Company company, Dictionary<Guid, string> invoiceByLine)
        {
            mapped.OriginalLineGuid = ReferenceIndex.GuidOf(reference);
            if (mapped.OriginalLineGuid == null) return;

            if (!invoiceByLine.TryGetValue(reference.Guid, out string invoiceGuid))
            {
                var original = reference.Load(company);
                invoiceGuid = ReferenceIndex.GuidOf(Property(original, "ParentTransactionReference") as EntityReference);
                invoiceByLine.Add(reference.Guid, invoiceGuid);
            }
            mapped.InvoiceGuid = invoiceGuid;
        }

        private List<TBody> ReadTransactions<TSource, TBody>(
            string entity, string companyName, string updatedAt, string updatedBefore,
            bool includeMissingTimestamps, bool customers, bool inventoryItems,
            Func<Company, IEnumerable<TSource>> load, Func<TSource, Company, ReferenceIndex, TBody> map,
            Func<Company, IEnumerable<TSource>, IReadOnlyDictionary<string, DateTime>> relatedChanges = null)
            where TSource : Transaction
            where TBody : TransactionBodyBase
        {
            EnsureCompanyConnected(companyName);
            var results = new List<TBody>();
            if (CurrentCompanyDesconnected) return results;

            var company = CompanyManager.Instance.CurrentCompany;
            DateTime? after = ParseCutoff(updatedAt);
            DateTime? before = ParseCutoff(updatedBefore);
            using (var timer = new ReadTimer(entity))
            {
                var index = BuildReferenceIndex(accounts: true, customers: customers, vendors: !customers,
                    inventoryItems: inventoryItems, timer: timer);
                timer.Stage("transaction Load()");
                var records = load(company);
                var changesById = relatedChanges?.Invoke(company, records);
                int total = 0;
                int withoutTimestamp = 0;
                foreach (var source in records)
                {
                    total++;
                    timer.Tick();
                    DateTime? modified = source.LastSavedAt;
                    if (changesById != null && changesById.TryGetValue(ReferenceIndex.GuidOf(source.Key) ?? "", out DateTime related)
                        && (!HasTimestamp(modified) || related > modified))
                    {
                        modified = related;
                    }
                    if (!HasTimestamp(modified)) withoutTimestamp++;
                    if (!InModifiedWindow(modified, after, before, includeMissingTimestamps)) continue;
                    var body = map(source, company, index);
                    MapTransactionHeader(body, source, index);
                    body.LastSavedAt = Timestamp(modified);
                    results.Add(body);
                }
                LogFilterOutcome(entity, total, withoutTimestamp, results.Count, after, before, includeMissingTimestamps);
                timer.Complete(results.Count);
                return results;
            }
        }
    }
}
