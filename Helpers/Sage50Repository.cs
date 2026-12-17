using Sage.Peachtree.API;
using Sage.Peachtree.API.Collections.Generic;
using Sage50Connector.Models.Rutter;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Sage50Connector.Helpers
{
    public partial class Sage50Repository
    {
        private static Sage50Repository m_sage50repository;
        CompanyManager m_compManager;
        private Sage50Repository()
        {
            m_compManager = CompanyManager.Instance;
        }
        public static Sage50Repository Instance
        {
            get
            {
                if (m_sage50repository == null)
                    m_sage50repository = new Sage50Repository();

                return m_sage50repository;
            }
        }
        public bool CurrentCompanyDesconnected
        {
            get
            {
                return Sage50Connector.Instance.CurrentCompany == null;
            }
        }
        public string CurrentCompanyName
        {
            get
            {
                return Sage50Connector.Instance.CurrentCompany.CompanyIdentifier.CompanyName;
            }
        }
        public List<string> Companies
        {
            get
            {
                return m_compManager.CompaniesName;
            }
        }
        public string OpenCompany(string compName)
        {
            CompanyIdentifier company = m_compManager.ResolveConfiguredCompany(
                compName, Program.CompanyGuid, Program.DatabaseName);
            return company == null
                ? (string.IsNullOrWhiteSpace(Program.CompanyGuid)
                    ? "Error: There are no companies with that name"
                    : "Error: The configured Sage 50 company could not be found by its ID")
                : m_compManager.OpenCompany(company);
        }
        public void CloseCompany()
        {
            if (m_compManager != null)
            {
                m_compManager.CloseCompany();
            }
        }

        public List<ChartofAccount> GetAccounts(string companyName)
        {
            EnsureCompanyConnected(companyName);
            if (!CurrentCompanyDesconnected)
            {
                AccountList acctList = CompanyManager.Instance.CurrentCompany.Factories.AccountFactory.List();
                acctList.Load();
                List<ChartofAccount> accounts = acctList.Select(acct => new ChartofAccount
                {
                    ID = acct.ID,
                    Description = acct.Description,
                    Classification = acct.Classification.ToString(),
                    IsInactive = acct.IsInactive,
                    Key = acct.Key, // Assuming 'Guid' is the property name in the Account class
                }).ToList();
                return accounts;
            }
            return new List<ChartofAccount>();
        }

        /// <summary>
        /// The company itself — Sage's one company-level record.
        ///
        /// There is no factory for this and no list to page: the fields hang off
        /// the open Company object, so "fetching" it is opening the company. It is
        /// returned as a one-element list so the LIST_FETCH path pages it like
        /// anything else and finishes in a single page.
        ///
        /// Sage records no timestamp against the company, so there is nothing to
        /// filter on and updatedAt is deliberately not a parameter — an
        /// incremental sync re-sends this record and Rutter dedupes it on $.id.
        /// It is one row.
        /// </summary>
        public CompanyInfo GetCompanyInfo(string companyName)
        {
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return null;
            }

            Company company = CompanyManager.Instance.CurrentCompany;
            CompanyIdentifier identifier = company.CompanyIdentifier;
            NameAndAddress companyAddress = company.Address;
            Address address = companyAddress == null ? null : companyAddress.Address;

            var info = new CompanyInfo
            {
                ID = identifier.Guid.ToString(),
                Name = identifier.CompanyName ?? "",
                LegalName = companyAddress == null ? "" : (companyAddress.Name ?? ""),
                AccountingMethod = company.AccountingMethod.ToString(),
                Address1 = address == null ? "" : (address.Address1 ?? ""),
                Address2 = address == null ? "" : (address.Address2 ?? ""),
                City = address == null ? "" : (address.City ?? ""),
                State = address == null ? "" : (address.State ?? ""),
                Zip = address == null ? "" : (address.Zip ?? ""),
                Country = address == null ? "" : (address.Country ?? ""),
                DatabaseName = identifier.DatabaseName ?? "",
                ServerName = identifier.ServerName ?? "",
                SchemaVersion = identifier.SchemaVersion ?? "",
            };

            // A company can have none of these configured, and one that will not
            // tell us its periods is still a company worth reporting.
            //
            // The collection is sparse, not an ordered dense range: Sage divides a
            // fiscal year into "as many as 13 periods" and the SDK notes that the
            // internal set "include[s] a thirteenth period, which many companies
            // may not use". Unused slots carry DateTime.MinValue, so indexing [0]
            // and [Count-1] reported 0001-01-01 for Bellwether — a company with
            // perfectly ordinary periods. Take the extremes of the populated
            // entries instead.
            try
            {
                var periods = company.Defaults.GeneralLedger.AccountingPeriods;
                var configured = periods == null
                    ? new List<AccountingPeriod>()
                    : periods.Where(p => p.From != DateTime.MinValue && p.To != DateTime.MinValue).ToList();

                if (configured.Count > 0)
                {
                    info.FiscalYearStart = configured.Min(p => p.From).ToString("yyyy-MM-dd");
                    info.FiscalYearEnd = configured.Max(p => p.To).ToString("yyyy-MM-dd");
                }
                else if (periods != null && periods.Count > 0)
                {
                    global::Sage50Connector.Program.WriteToFile(
                        "COMPANY_INFO: " + periods.Count + " accounting period slot(s), none populated.");
                }
            }
            catch (Exception ex)
            {
                global::Sage50Connector.Program.WriteToFile(
                    "COMPANY_INFO: could not read accounting periods: " + ex.Message);
            }

            global::Sage50Connector.Program.WriteToFile(
                "COMPANY_INFO: company '" + info.Name + "' (" + info.ID + "), "
                    + info.AccountingMethod + ", periods "
                    + (info.FiscalYearStart ?? "unknown") + " to " + (info.FiscalYearEnd ?? "unknown"));

            return info;
        }

        /// <summary>
        /// Whether Sage actually recorded when this record last changed. Records
        /// that have not been touched since the company was created come back with
        /// LastSavedAt null (or DateTime default).
        /// </summary>
        private static bool HasTimestamp(DateTime? lastSavedAt)
        {
            return lastSavedAt != null && lastSavedAt != default(DateTime);
        }

        /// <summary>
        /// Modified-time window for QBD-style historical batches and incremental
        /// side refresh.
        ///
        /// - after: inclusive lower bound (null = no lower bound)
        /// - before: exclusive upper bound (null = no upper bound)
        /// - includeMissingTimestamps: when false, rows with no LastSavedAt are
        ///   dropped (recent historical batch); when true they are included so
        ///   side refresh / deepest historical batch still delivers them.
        /// </summary>
        private static bool InModifiedWindow(
            DateTime? lastSavedAt,
            DateTime? after,
            DateTime? before,
            bool includeMissingTimestamps)
        {
            if (!HasTimestamp(lastSavedAt))
            {
                return includeMissingTimestamps;
            }
            if (after != null && lastSavedAt < after)
            {
                return false;
            }
            if (before != null && lastSavedAt >= before)
            {
                return false;
            }
            return true;
        }

        /// <summary>Backward-compatible alias used by callers that only have after.</summary>
        private static bool ChangedSince(DateTime? lastSavedAt, DateTime? cutoff)
        {
            return InModifiedWindow(lastSavedAt, cutoff, null, includeMissingTimestamps: true);
        }

        /// <summary>
        /// Logs where a transaction read spends its time. On a real customer file
        /// (2026-10-04) 4,869 bills took 46 hours with nothing logged between
        /// "Resolved company" and the result, so it was impossible to tell a slow
        /// Load() from slow per-record line access. These lines answer that.
        /// </summary>
        private sealed class ReadTimer : IDisposable
        {
            private const int TickEvery = 250;
            private readonly string m_entity;
            private readonly object m_lock = new object();
            private readonly System.Diagnostics.Stopwatch m_watch = System.Diagnostics.Stopwatch.StartNew();
            private readonly System.Threading.Timer m_heartbeat;
            private string m_phase = "starting read";
            private double m_phaseStarted;
            private int m_records;
            private bool m_disposed;
            private bool m_completed;

            public ReadTimer(string entity)
            {
                m_entity = entity;
                Mark("read started");
                // Only inspect our counters here. Never call the Sage SDK from this thread.
                m_heartbeat = new System.Threading.Timer(_ => Heartbeat(), null, 60000, 60000);
            }

            private void Log(string message)
            {
                // Diagnostic failures must not fail a fetch or crash a timer thread.
                try
                {
                    global::Sage50Connector.Program.WriteToFile(m_entity + ": " + message
                        + " at " + m_watch.Elapsed.TotalSeconds.ToString("F1") + "s.");
                }
                catch { }
            }

            private void Heartbeat()
            {
                lock (m_lock)
                {
                    if (m_disposed) return;
                    Log("still reading; phase=" + m_phase + "; record=" + m_records
                        + "; phaseElapsed=" + (m_watch.Elapsed.TotalSeconds - m_phaseStarted).ToString("F1") + "s");
                }
            }

            public void Stage(string phase)
            {
                lock (m_lock)
                {
                    double elapsed = m_watch.Elapsed.TotalSeconds - m_phaseStarted;
                    if (elapsed >= 5)
                        Log("slow phase=" + m_phase + "; record=" + m_records + "; duration=" + elapsed.ToString("F1") + "s");
                    m_phase = phase;
                    m_phaseStarted = m_watch.Elapsed.TotalSeconds;
                }
            }

            public void Mark(string step)
            {
                lock (m_lock) { Log(step); }
            }

            public void Tick()
            {
                lock (m_lock)
                {
                    m_records++;
                    if (m_records == 1 || m_records % TickEvery == 0)
                        Log("reached record " + m_records);
                }
                Stage("record header and modified-window filter");
            }

            public void Complete(int returned)
            {
                Stage("read complete");
                lock (m_lock)
                {
                    m_completed = true;
                    Log("read complete; scanned=" + m_records + "; returned=" + returned);
                }
            }

            public void Dispose()
            {
                lock (m_lock)
                {
                    if (!m_completed)
                        Log("read exited before completion; phase=" + m_phase + "; record=" + m_records);
                    m_disposed = true;
                }
                m_heartbeat.Dispose();
            }
        }

        private static void LogFilterOutcome(
            string entity,
            int total,
            int withoutTimestamp,
            int returned,
            DateTime? after,
            DateTime? before = null,
            bool includeMissing = true)
        {
            global::Sage50Connector.Program.WriteToFile(
                string.Format(
                    "{0}: Sage returned {1}; {2} had no LastSavedAt; {3} passed window after={4} before={5} includeMissing={6}.",
                    entity,
                    total,
                    withoutTimestamp,
                    returned,
                    after.HasValue ? after.Value.ToString("o") : "none",
                    before.HasValue ? before.Value.ToString("o") : "none",
                    includeMissing
                )
            );
        }

        #region transaction reads

        /// <summary>Parses the job's updated_at cutoff, or null for "everything".</summary>
        private static DateTime? ParseCutoff(string updatedAt)
        {
            if (string.IsNullOrEmpty(updatedAt))
            {
                return null;
            }
            return DateTime.Parse(updatedAt);
        }

        /// <summary>
        /// A date with no time, which is what Sage stores for transaction dates.
        /// Sending a date rather than a timestamp keeps a timezone conversion
        /// somewhere downstream from moving a transaction to the previous day.
        /// </summary>
        private static string DateOnly(DateTime? value)
        {
            if (value == null || value == default(DateTime))
            {
                return null;
            }
            return value.Value.ToString("yyyy-MM-dd");
        }

        /// <summary>ISO 8601, or null when Sage never set the value.</summary>
        private static string Timestamp(DateTime? value)
        {
            if (!HasTimestamp(value))
            {
                return null;
            }
            return value.Value.ToString("o");
        }

        /// <summary>
        /// Reads the lists whose IDs transaction references point at, and indexes
        /// them by key. Only what a given entity needs is loaded — a journal entry
        /// never names a customer.
        /// </summary>
        private ReferenceIndex BuildReferenceIndex(bool accounts, bool customers, bool vendors, bool inventoryItems = false, ReadTimer timer = null)
        {
            var index = new ReferenceIndex();
            var factories = CompanyManager.Instance.CurrentCompany.Factories;

            if (accounts)
            {
                timer?.Stage("Account lookup Load()");
                timer?.Mark("Account lookup Load() starting");
                var list = factories.AccountFactory.List();
                list.Load();
                timer?.Mark("Account lookup Load() returned");
                timer?.Stage("Account lookup enumeration");
                int count = 0;
                foreach (Account account in list)
                {
                    count++;
                    index.Add(account.Key, account.ID);
                }
                timer?.Mark("Account lookup enumeration complete; rows=" + count);
            }

            if (customers)
            {
                timer?.Stage("Customer lookup Load()");
                timer?.Mark("Customer lookup Load() starting");
                var list = factories.CustomerFactory.List();
                list.Load();
                timer?.Mark("Customer lookup Load() returned");
                timer?.Stage("Customer lookup enumeration");
                int count = 0;
                foreach (Customer customer in list)
                {
                    count++;
                    index.Add(customer.Key, customer.ID);
                }
                timer?.Mark("Customer lookup enumeration complete; rows=" + count);
            }

            if (vendors)
            {
                timer?.Stage("Vendor lookup Load()");
                timer?.Mark("Vendor lookup Load() starting");
                var list = factories.VendorFactory.List();
                list.Load();
                timer?.Mark("Vendor lookup Load() returned");
                timer?.Stage("Vendor lookup enumeration");
                int count = 0;
                foreach (Vendor vendor in list)
                {
                    count++;
                    index.Add(vendor.Key, vendor.ID);
                }
                timer?.Mark("Vendor lookup enumeration complete; rows=" + count);
            }

            if (inventoryItems)
            {
                timer?.Stage("InventoryItem lookup Load()");
                timer?.Mark("InventoryItem lookup Load() starting");
                var list = factories.InventoryItemFactory.List();
                list.Load();
                timer?.Mark("InventoryItem lookup Load() returned");
                timer?.Stage("InventoryItem lookup enumeration");
                int count = 0;
                foreach (var item in list)
                {
                    count++;
                    object key = Property(item, "Key");
                    object id = Property(item, "ID");
                    EntityReference reference = key as EntityReference;
                    index.Add(reference, id == null ? null : id.ToString());
                }
                timer?.Mark("InventoryItem lookup enumeration complete; rows=" + count);
            }

            return index;
        }

        /// <summary>
        /// Sage pads a transaction's line collection with unused slots, the same
        /// way it pads accounting periods. An unused line is not a zero-amount
        /// line, it is not a line at all, so it must not be reported.
        /// </summary>
        private static bool IsRealLine(TransactionLine line)
        {
            return line != null && line.IsUsed;
        }

        /// <summary>
        /// Payment-only. FatPipe checks (Pylon #14958) keep a real expense
        /// distribution in slots Sage marks unused. Invoices, bills, journal
        /// entries, and receipts stay on <see cref="IsRealLine"/>. A failure
        /// while reading an unused slot is not recoverable, so a blank padding
        /// row cannot fail the sync.
        /// </summary>
        private static bool IsRecoverableUnusedExpenseLine(TransactionLine line)
        {
            if (line == null || line.IsUsed)
            {
                return false;
            }

            try
            {
                EntityReference account = line.AccountReference;
                if (account == null || account.IsEmpty)
                {
                    return false;
                }

                return line.Amount != 0m;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool UnusedExpenseLineHasAccountOrAmount(TransactionLine line)
        {
            if (line == null)
            {
                return false;
            }

            bool hasAccount = false;
            bool hasAmount = false;
            try
            {
                EntityReference account = line.AccountReference;
                hasAccount = account != null && !account.IsEmpty;
            }
            catch (Exception)
            {
                hasAccount = false;
            }

            try
            {
                hasAmount = line.Amount != 0m;
            }
            catch (Exception)
            {
                hasAmount = false;
            }

            return hasAccount || hasAmount;
        }

        /// <summary>
        /// Payment invoice lines are read as AmountPaid first, then the base
        /// line Amount. Either property can throw on an unused slot.
        /// </summary>
        private static bool UnusedInvoiceLineHasAmount(PaymentInvoiceLine line)
        {
            if (line == null)
            {
                return false;
            }

            bool hasAmountPaid = false;
            bool hasAmount = false;
            try
            {
                hasAmountPaid = line.AmountPaid != 0m;
            }
            catch (Exception)
            {
                hasAmountPaid = false;
            }

            try
            {
                hasAmount = line.Amount != 0m;
            }
            catch (Exception)
            {
                hasAmount = false;
            }

            return hasAmountPaid || hasAmount;
        }

        private static SageAddressBody MapAddress(NameAndAddress source)
        {
            if (source == null)
            {
                return null;
            }

            Address address = source.Address;
            return new SageAddressBody
            {
                Name = source.Name,
                Address1 = address == null ? null : address.Address1,
                Address2 = address == null ? null : address.Address2,
                City = address == null ? null : address.City,
                State = address == null ? null : address.State,
                Zip = address == null ? null : address.Zip,
                Country = address == null ? null : address.Country,
            };
        }

        /// <summary>
        /// Fills the fields every transaction shares. The concrete reads add the
        /// party and the lines.
        /// </summary>
        private static void MapTransactionHeader(TransactionBodyBase body, Transaction source, ReferenceIndex index)
        {
            body.ID = ReferenceIndex.GuidOf(source.Key);
            body.ReferenceNumber = source.ReferenceNumber;
            body.Date = DateOnly(source.Date);
            body.Amount = source.Amount;
            body.IsPosted = source.IsPosted;
            body.AccountID = index.Resolve(source.AccountReference);
            body.LastSavedAt = Timestamp(source.LastSavedAt);
        }

        private static void MapLineBase(TransactionLineBodyBase body, TransactionLine source, ReferenceIndex index)
        {
            body.ID = ReferenceIndex.GuidOf(source.Key);
            body.AccountID = index.Resolve(source.AccountReference);
            body.Amount = source.Amount;
            body.Description = source.Description;
        }

        /// <summary>
        /// Builds a line that has no quantity or item — Sage's retainage lines,
        /// which carry only the base transaction-line fields plus a job.
        /// </summary>
        private static TBody MakeBaseLine<TBody>(
            TransactionLine line,
            string lineType,
            EntityReference job,
            ReferenceIndex index)
            where TBody : TransactionLineBodyBase, new()
        {
            var body = new TBody
            {
                LineType = lineType,
                JobGuid = ReferenceIndex.GuidOf(job),
            };
            MapLineBase(body, line, index);
            return body;
        }

        /// <summary>
        /// Builds a line-item line. The quantity, price and item reference are
        /// passed in rather than read here because Sage declares them on each
        /// concrete line type instead of on a shared interface, so there is
        /// nothing generic to read them through.
        /// </summary>
        private static TBody MakeItemLine<TBody>(
            TransactionLine line,
            string lineType,
            decimal quantity,
            decimal unitPrice,
            EntityReference inventoryItem,
            EntityReference job,
            ReferenceIndex index)
            where TBody : ItemLineBodyBase, new()
        {
            var body = new TBody
            {
                LineType = lineType,
                Quantity = quantity,
                UnitPrice = unitPrice,
                InventoryItemGuid = ReferenceIndex.GuidOf(inventoryItem),
                InventoryItemID = index.ResolveInventoryItem(inventoryItem),
                JobGuid = ReferenceIndex.GuidOf(job),
            };
            MapLineBase(body, line, index);
            return body;
        }

        private static object Property(object source, string name)
        {
            if (source == null) return null;
            // Some Sage runtime subtypes expose both ID and Id through their
            // inheritance hierarchy. GetProperty with IgnoreCase throws an
            // AmbiguousMatchException in that case, which broke every mapper
            // that built the inventory-item reference index. Prefer an exact
            // SDK spelling and only fall back to case-insensitive matching.
            PropertyInfo[] properties = source.GetType().GetProperties(
                BindingFlags.Instance | BindingFlags.Public);
            PropertyInfo property = properties.FirstOrDefault(candidate =>
                candidate.GetIndexParameters().Length == 0 &&
                string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (property == null)
            {
                property = properties.FirstOrDefault(candidate =>
                    candidate.GetIndexParameters().Length == 0 &&
                    string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            }
            return property == null ? null : property.GetValue(source, null);
        }

        private static string StringProperty(object source, string name)
        {
            object value = Property(source, name);
            return value == null ? null : value.ToString();
        }

        private static bool BoolProperty(object source, string name)
        {
            object value = Property(source, name);
            return value != null && Convert.ToBoolean(value);
        }

        private static decimal? DecimalProperty(object source, string name)
        {
            object value = Property(source, name);
            if (value == null) return null;
            return Convert.ToDecimal(value);
        }

        private static DateTime? DateProperty(object source, string name)
        {
            object value = Property(source, name);
            if (value == null) return null;
            DateTime date;
            return DateTime.TryParse(value.ToString(), out date) ? date : (DateTime?)null;
        }

        private static string ItemReferenceID(object item, ReferenceIndex index, params string[] names)
        {
            foreach (string name in names)
            {
                EntityReference reference = Property(item, name) as EntityReference;
                string id = index.ResolveInventoryItem(reference);
                if (id != null) return id;
            }
            return null;
        }

        /// <summary>Inventory items. Reflection is intentional: Sage has added
        /// subtype-specific item properties between SDK releases.</summary>
        public List<InventoryItemBody> GetItems(string companyName)
        {
            var results = new List<InventoryItemBody>();
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected) return results;

            var list = CompanyManager.Instance.CurrentCompany.Factories.InventoryItemFactory.List();
            list.Load();
            var index = BuildReferenceIndex(accounts: true, customers: false, vendors: true, inventoryItems: false);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                string id = StringProperty(item, "ID");
                if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("Sage inventory item has no ID.");
                if (!seen.Add(id)) throw new InvalidOperationException("Duplicate Sage inventory item ID: " + id);
                object key = Property(item, "Key");
                DateTime? quantityDate = DateTime.Today;
                decimal? quantity = null;
                MethodInfo quantityMethod = item.GetType().GetMethod("QuantityOnHand", new[] { typeof(DateTime) });
                if (quantityMethod != null)
                {
                    quantity = Convert.ToDecimal(quantityMethod.Invoke(item, new object[] { quantityDate.Value }));
                }
                results.Add(new InventoryItemBody
                {
                    ID = id,
                    Guid = Property(key, "Guid") == null ? null : Property(key, "Guid").ToString(),
                    Description = StringProperty(item, "Description"),
                    PartNumber = StringProperty(item, "PartNumber"),
                    ItemType = item.GetType().Name,
                    IsInactive = BoolProperty(item, "IsInactive"),
                    LastSavedAt = Timestamp(DateProperty(item, "LastSavedAt")),
                    QuantityOnHand = quantity,
                    SalesDescription = StringProperty(item, "SalesDescription"),
                    PurchaseDescription = StringProperty(item, "PurchaseDescription"),
                    SalesAccountID = ItemReferenceID(item, index, "SalesAccountReference", "SalesAccount"),
                    InventoryAccountID = ItemReferenceID(item, index, "InventoryAccountReference", "InventoryAccount"),
                    CogsAccountID = ItemReferenceID(item, index, "COGSAccountReference", "CogsAccountReference", "COGSAccount"),
                });
            }
            return results.OrderBy(x => x.ID, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// General journal entries. The only entity here whose lines are the
        /// whole point — the header carries no party at all.
        /// </summary>
        public List<JournalEntryBody> GetJournalEntries(
            string companyName,
            string updatedAt = null,
            string updatedBefore = null,
            bool includeMissingTimestamps = true)
        {
            var results = new List<JournalEntryBody>();
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return results;
            }

            DateTime? after = ParseCutoff(updatedAt);
            DateTime? before = ParseCutoff(updatedBefore);
            using (var timer = new ReadTimer("JOURNAL_ENTRIES"))
            {
                ReferenceIndex index = BuildReferenceIndex(accounts: true, customers: false, vendors: false, timer: timer);
                timer.Mark("reference index built");
                timer.Stage("transaction Load()");
                timer.Mark("Sage Load() starting");

                var entries = CompanyManager.Instance.CurrentCompany.Factories.GeneralJournalEntryFactory.List();
                entries.Load();
                timer.Mark("Sage Load() returned");
                timer.Stage("transaction enumeration MoveNext()");

                int total = 0;
                int withoutTimestamp = 0;
                foreach (GeneralJournalEntry entry in entries)
                {
                    total++;
                    timer.Tick();
                    if (!HasTimestamp(entry.LastSavedAt))
                    {
                        withoutTimestamp++;
                    }
                    if (!InModifiedWindow(entry.LastSavedAt, after, before, includeMissingTimestamps))
                    {
                        timer.Stage("transaction enumeration MoveNext()");
                        continue;
                    }

                    var body = new JournalEntryBody
                    {
                        IsReversingTransaction = entry.IsReversingTransaction,
                        PartnerGuid = ReferenceIndex.GuidOf(entry.PartnerReference),
                    };
                    MapTransactionHeader(body, entry, index);

                    timer.Stage("lines GeneralJournalEntryLines");
                    if (entry.GeneralJournalEntryLines != null)
                    {
                        foreach (GeneralJournalEntryLine line in entry.GeneralJournalEntryLines)
                        {
                            if (!IsRealLine(line))
                            {
                                continue;
                            }
                            body.Lines.Add(MakeBaseLine<JournalEntryLineBody>(
                                line, "journal", line.JobReference, index));
                        }
                    }

                    results.Add(body);
                    timer.Stage("transaction enumeration MoveNext()");
                }

                LogFilterOutcome("JOURNAL_ENTRIES", total, withoutTimestamp, results.Count, after, before, includeMissingTimestamps);
                timer.Complete(results.Count);
                return results;
            }
        }

        /// <summary>Sales invoices — accounts receivable.</summary>
        public List<InvoiceBody> GetInvoices(
            string companyName,
            string updatedAt = null,
            string updatedBefore = null,
            bool includeMissingTimestamps = true)
        {
            var results = new List<InvoiceBody>();
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return results;
            }

            DateTime? after = ParseCutoff(updatedAt);
            DateTime? before = ParseCutoff(updatedBefore);
            using (var timer = new ReadTimer("INVOICES"))
            {
                ReferenceIndex index = BuildReferenceIndex(accounts: true, customers: true, vendors: false, inventoryItems: true, timer: timer);
                timer.Mark("reference index built");
                timer.Stage("transaction Load()");
                timer.Mark("Sage Load() starting");

                var invoices = CompanyManager.Instance.CurrentCompany.Factories.SalesInvoiceFactory.List();
                invoices.Load();
                timer.Mark("Sage Load() returned");
                timer.Stage("transaction enumeration MoveNext()");

                int total = 0;
                int withoutTimestamp = 0;
                foreach (SalesInvoice invoice in invoices)
                {
                    total++;
                    timer.Tick();
                    if (!HasTimestamp(invoice.LastSavedAt))
                    {
                        withoutTimestamp++;
                    }
                    if (!InModifiedWindow(invoice.LastSavedAt, after, before, includeMissingTimestamps))
                    {
                        timer.Stage("transaction enumeration MoveNext()");
                        continue;
                    }

                    var body = MapInvoice(invoice, index, timer);
                    results.Add(body);
                    timer.Stage("transaction enumeration MoveNext()");
                }

                LogFilterOutcome("INVOICES", total, withoutTimestamp, results.Count, after, before, includeMissingTimestamps);
                timer.Complete(results.Count);
                return results;
            }
        }

        private InvoiceBody MapInvoice(SalesInvoice invoice, ReferenceIndex index, ReadTimer timer = null)
        {
            var body = new InvoiceBody
            {
                CustomerID = index.Resolve(invoice.CustomerReference),
                AmountDue = invoice.AmountDue,
                DateDue = DateOnly(invoice.DateDue),
                DiscountAmount = invoice.DiscountAmount,
                DiscountDate = DateOnly(invoice.DiscountDate),
                FreightAmount = invoice.FreightAmount,
                SalesTaxAmount = invoice.SalesTaxAmount,
                CustomerPurchaseOrderNumber = invoice.CustomerPurchaseOrderNumber,
                TermsDescription = invoice.TermsDescription,
                ShipDate = DateOnly(invoice.ShipDate),
                ShipVia = invoice.ShipVia,
                DropShip = invoice.DropShip,
                CustomerNote = invoice.CustomerNote,
                InternalNote = invoice.InternalNote,
                StatementNote = invoice.StatementNote,
                FreightAccountID = index.Resolve(invoice.FreightAccountReference),
                SalesRepresentativeGuid = ReferenceIndex.GuidOf(invoice.SalesRepresentativeReference),
                SalesTaxCodeGuid = ReferenceIndex.GuidOf(invoice.SalesTaxCodeReference),
                ShipToAddress = MapAddress(invoice.ShipToAddress),
            };
            MapTransactionHeader(body, invoice, index);

            // An invoice's lines live in whichever collection matches what it
            // was raised from, so all four are read and merged. Reading only
            // ApplyToSalesLines silently lost every line of the invoices
            // raised from sales orders.
            timer?.Stage("lines ApplyToSalesLines");
            if (invoice.ApplyToSalesLines != null)
            {
                foreach (SalesInvoiceSalesLine line in invoice.ApplyToSalesLines)
                {
                    if (!IsRealLine(line)) { continue; }
                    body.Lines.Add(MakeItemLine<InvoiceLineBody>(
                        line, "sales", line.Quantity, line.UnitPrice,
                        line.InventoryItemReference, line.JobReference, index));
                }
            }

            timer?.Stage("lines ApplyToSalesOrderLines");
            if (invoice.ApplyToSalesOrderLines != null)
            {
                foreach (SalesInvoiceSalesOrderLine line in invoice.ApplyToSalesOrderLines)
                {
                    if (!IsRealLine(line)) { continue; }
                    body.Lines.Add(MakeItemLine<InvoiceLineBody>(
                        line, "salesOrder", line.Quantity, line.UnitPrice,
                        line.InventoryItemReference, line.JobReference, index));
                }
            }

            timer?.Stage("lines ApplyToProposalLines");
            if (invoice.ApplyToProposalLines != null)
            {
                foreach (SalesInvoiceProposalLine line in invoice.ApplyToProposalLines)
                {
                    if (!IsRealLine(line)) { continue; }
                    body.Lines.Add(MakeItemLine<InvoiceLineBody>(
                        line, "proposal", line.Quantity, line.UnitPrice,
                        line.InventoryItemReference, line.JobReference, index));
                }
            }

            // Retainage is money withheld, not a sale, and Sage gives these
            // lines no quantity, price or item at all.
            timer?.Stage("lines WithholdRetainageLines");
            if (invoice.WithholdRetainageLines != null)
            {
                foreach (SalesInvoiceRetainageLine line in invoice.WithholdRetainageLines)
                {
                    if (!IsRealLine(line)) { continue; }
                    body.Lines.Add(MakeBaseLine<InvoiceLineBody>(
                        line, "retainage", line.JobReference, index));
                }
            }
            return body;
        }

        /// <summary>Keep only keys and one report page, never a hydrated full invoice list.</summary>
        internal InvoiceWindowReader OpenInvoiceReader(string companyName, string updatedAt,
            string updatedBefore, bool includeMissingTimestamps, string startDate, string endDate)
        {
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected) throw new InvalidOperationException("Sage company is disconnected.");
            var company = CompanyManager.Instance.CurrentCompany;
            var factory = company.Factories.SalesInvoiceFactory;
            var after = ParseCutoff(updatedAt);
            var before = ParseCutoff(updatedBefore);
            var start = ParseCutoff(startDate)?.Date;
            var end = ParseCutoff(endDate)?.Date;
            var index = BuildReferenceIndex(true, true, false, true);
            var inventory = CaptureInvoiceInventory();
            return new InvoiceWindowReader(inventory.Item1, inventory.Item2, inventory.Item3,
                (lower, upper) =>
                {
                    CheckInvoiceCompany(company);
                    var list = factory.List();
                    var modifiers = LoadModifiers.Create();
                    modifiers.Filters = FilterExpression.AndAlso(
                        FilterExpression.GreaterThanOrEqual(FilterExpression.Property("SalesInvoice.Date"), FilterExpression.Constant(lower)),
                        FilterExpression.LessThan(FilterExpression.Property("SalesInvoice.Date"), FilterExpression.Constant(upper)));
                    list.Load(modifiers);
                    // Do not return the list or its entities: the SDK lazily retains hydrated rows.
                    return list.Keys.Select(key => key.Guid).OrderBy(key => key).ToList();
                },
                key =>
                {
                    CheckInvoiceCompany(company);
                    var invoice = factory.Load(EntityReference.Create<SalesInvoice>(key));
                    if (invoice == null) throw new InvalidOperationException("An invoice disappeared during sync; retry the refresh.");
                    if (!InModifiedWindow(invoice.LastSavedAt, after, before, includeMissingTimestamps)) return null;
                    // Preserve the existing inclusive job date bounds and missing-date behavior.
                    var date = invoice.Date;
                    if (date != default(DateTime) && ((start.HasValue && date.Date < start.Value) ||
                        (end.HasValue && date.Date > end.Value))) return null;
                    return MapInvoice(invoice, index);
                });
        }

        private static void CheckInvoiceCompany(Company company)
        {
            if (!ReferenceEquals(company, CompanyManager.Instance.CurrentCompany))
                throw new InvalidOperationException("Sage session changed during invoice sync; retry the refresh.");
        }

        private Tuple<List<Guid>, DateTime?, DateTime?> CaptureInvoiceInventory()
        {
            var list = CompanyManager.Instance.CurrentCompany.Factories.SalesInvoiceFactory.List();
            var modifiers = LoadModifiers.Create();
            modifiers.Sorts.Add(SortExpression.OrderByAscending("SalesInvoice.Date"));
            list.Load(modifiers);
            var keys = list.Keys.ToList();
            DateTime? first = null, last = null;
            // Missing dates sort at the beginning. Read headers only to discover the
            // actual historical extent; current accounting periods are not a history bound.
            foreach (var key in keys)
            {
                var date = list[key].Date;
                if (date != default(DateTime)) { first = date.Date; break; }
            }
            for (int i = keys.Count - 1; i >= 0; i--)
            {
                var date = list[keys[i]].Date;
                if (date != default(DateTime)) { last = date.Date; break; }
            }
            return Tuple.Create(keys.Select(key => key.Guid).ToList(), first, last);
        }

        /// <summary>Purchase invoices — accounts payable.</summary>
        public List<BillBody> GetBills(
            string companyName,
            string updatedAt = null,
            string updatedBefore = null,
            bool includeMissingTimestamps = true)
        {
            var results = new List<BillBody>();
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return results;
            }

            DateTime? after = ParseCutoff(updatedAt);
            DateTime? before = ParseCutoff(updatedBefore);
            using (var timer = new ReadTimer("BILLS"))
            {
                ReferenceIndex index = BuildReferenceIndex(accounts: true, customers: false, vendors: true, inventoryItems: true, timer: timer);
                timer.Mark("reference index built");
                timer.Stage("transaction Load()");
                timer.Mark("Sage Load() starting");

                var bills = CompanyManager.Instance.CurrentCompany.Factories.PurchaseInvoiceFactory.List();
                bills.Load();
                timer.Mark("Sage Load() returned");
                timer.Stage("transaction enumeration MoveNext()");

                int total = 0;
                int withoutTimestamp = 0;
                foreach (PurchaseInvoice bill in bills)
                {
                    total++;
                    timer.Tick();
                    if (!HasTimestamp(bill.LastSavedAt))
                    {
                        withoutTimestamp++;
                    }
                    if (!InModifiedWindow(bill.LastSavedAt, after, before, includeMissingTimestamps))
                    {
                        timer.Stage("transaction enumeration MoveNext()");
                        continue;
                    }

                    var body = new BillBody
                    {
                        VendorID = index.Resolve(bill.VendorReference),
                        AmountDue = bill.AmountDue,
                        DateDue = DateOnly(bill.DateDue),
                        DiscountAmount = bill.DiscountAmount,
                        DiscountDate = DateOnly(bill.DiscountDate),
                        CustomerSalesOrderNumber = bill.CustomerSalesOrderNumber,
                        TermsDescription = bill.TermsDescription,
                        ShipVia = bill.ShipVia,
                        DropShip = bill.DropShip,
                        VendorNote = bill.VendorNote,
                        InternalNote = bill.InternalNote,
                        WaitingForBill = bill.WaitingForBill,
                        ShipToAddress = MapAddress(bill.ShipToAddress),
                    };
                    MapTransactionHeader(body, bill, index);

                    // Same split as invoices: a bill entered directly keeps its lines
                    // in ApplyToPurchasesLines, one raised from a purchase order in
                    // ApplyToOrderLines.
                    timer.Stage("lines ApplyToPurchasesLines");
                    if (bill.ApplyToPurchasesLines != null)
                    {
                        foreach (PurchaseInvoicePurchasesLine line in bill.ApplyToPurchasesLines)
                        {
                            if (!IsRealLine(line)) { continue; }
                            body.Lines.Add(MakeItemLine<BillLineBody>(
                                line, "purchases", line.Quantity, line.UnitPrice,
                                line.InventoryItemReference, line.JobReference, index));
                        }
                    }

                    timer.Stage("lines ApplyToOrderLines");
                    if (bill.ApplyToOrderLines != null)
                    {
                        foreach (PurchaseInvoiceOrderLine line in bill.ApplyToOrderLines)
                        {
                            if (!IsRealLine(line)) { continue; }
                            body.Lines.Add(MakeItemLine<BillLineBody>(
                                line, "purchaseOrder", line.Quantity, line.UnitPrice,
                                line.InventoryItemReference, line.JobReference, index));
                        }
                    }

                    timer.Stage("lines WithholdRetainageLines");
                    if (bill.WithholdRetainageLines != null)
                    {
                        foreach (PurchaseInvoiceRetainageLine line in bill.WithholdRetainageLines)
                        {
                            if (!IsRealLine(line)) { continue; }
                            body.Lines.Add(MakeBaseLine<BillLineBody>(
                                line, "retainage", line.JobReference, index));
                        }
                    }

                    results.Add(body);
                    timer.Stage("transaction enumeration MoveNext()");
                }

                LogFilterOutcome("BILLS", total, withoutTimestamp, results.Count, after, before, includeMissingTimestamps);
                timer.Complete(results.Count);
                return results;
            }
        }

        /// <summary>
        /// Payments. Sage models "write a check" and "pay a bill" as one type, so
        /// both line collections are reported: expense lines hit GL accounts
        /// directly, invoice lines settle bills that already exist.
        /// </summary>
        public List<ExpenseBody> GetExpenses(
            string companyName,
            string updatedAt = null,
            string updatedBefore = null,
            bool includeMissingTimestamps = true)
        {
            var results = new List<ExpenseBody>();
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return results;
            }

            DateTime? after = ParseCutoff(updatedAt);
            DateTime? before = ParseCutoff(updatedBefore);
            using (var timer = new ReadTimer("EXPENSES"))
            {
                ReferenceIndex index = BuildReferenceIndex(accounts: true, customers: false, vendors: true, timer: timer);
                timer.Mark("reference index built");
                timer.Stage("transaction Load()");
                timer.Mark("Sage Load() starting");

                var payments = CompanyManager.Instance.CurrentCompany.Factories.PaymentFactory.List();
                payments.Load();
                var company = CompanyManager.Instance.CurrentCompany;
                var advances = LoadVendorAdvances(company);
                var applications = new PrepaymentApplications(
                    advances.Select(advance => ReferenceIndex.GuidOf(advance.Key)), typeof(PurchaseInvoice), typeof(AdvancePayment));
                var refunds = new Lazy<IEnumerable<VendorReceipt>>(() => LoadVendorRefunds(company));
                var refundIds = new Lazy<HashSet<string>>(() => TransactionIds(refunds.Value));
                var resolveReference = new Lazy<Func<EntityReference, EntityReference>>(() =>
                    VendorSettlementReferences(company, advances.Cast<Transaction>().Concat(refunds.Value)));
                timer.Mark("Sage Load() returned");
                timer.Stage("transaction enumeration MoveNext()");

                int total = 0;
                int withoutTimestamp = 0;
                int expenseLineCount = 0;
                int invoiceLineCount = 0;
                int unusedExpenseLines = 0;
                int unusedExpenseWithAccountOrAmount = 0;
                int recoveredUnusedExpenseLines = 0;
                int paymentsWithRecoveredExpenseLines = 0;
                int unusedInvoiceLines = 0;
                int unusedInvoiceWithAmount = 0;
                int writeCheckPayments = 0;
                int writeCheckLines = 0;
                int writeCheckReadFailures = 0;
                foreach (Payment payment in payments)
                {
                    total++;
                    timer.Tick();
                    if (applications.IsAdvance(payment.Key)) continue;
                    bool changed = InModifiedWindow(payment.LastSavedAt, after, before, includeMissingTimestamps);
                    if (!changed && !applications.HasAdvances) continue;
                    var usedInvoiceLines = UsedLines(payment.ApplyToInvoiceLines).ToList();
                    if (applications.HasAdvances)
                    {
                        applications.Add(payment, usedInvoiceLines.Select(line =>
                            applications.Map(line, resolveReference.Value(line.InvoiceReference), line.AmountPaid, line.DiscountAmount)).ToList());
                    }
                    if (!HasTimestamp(payment.LastSavedAt))
                    {
                        withoutTimestamp++;
                    }
                    if (!changed)
                    {
                        timer.Stage("transaction enumeration MoveNext()");
                        continue;
                    }

                    var body = new ExpenseBody
                    {
                        VendorID = index.Resolve(payment.VendorReference),
                        TransactionKind = applications.IsNonCashSettlement(payment,
                            usedInvoiceLines.Select(line => resolveReference.Value(line.InvoiceReference)), refundIds)
                            ? "nonCashSettlement" : null,
                        Memo = payment.Memo,
                        PaymentMethod = payment.PaymentMethod,
                        DateSent = DateOnly(payment.DateSent),
                        IsElectronicPayment = payment.IsElectronicPayment,
                        ElectronicIdentifier = payment.ElectronicIdentifier,
                        DiscountAccountID = index.Resolve(payment.DiscountAccountReference),
                        MainAddress = MapAddress(payment.MainAddress),
                    };
                    MapTransactionHeader(body, payment, index);

                    timer.Stage("lines ApplyToExpenseLines");
                    bool recoveredOnThisPayment = false;
                    if (payment.ApplyToExpenseLines != null)
                    {
                        foreach (PaymentExpenseLine line in payment.ApplyToExpenseLines)
                        {
                            if (!IsRealLine(line))
                            {
                                if (line != null)
                                {
                                    unusedExpenseLines++;
                                    if (UnusedExpenseLineHasAccountOrAmount(line))
                                    {
                                        unusedExpenseWithAccountOrAmount++;
                                    }
                                }
                                if (!IsRecoverableUnusedExpenseLine(line))
                                {
                                    continue;
                                }
                                recoveredUnusedExpenseLines++;
                                recoveredOnThisPayment = true;
                            }
                            body.ExpenseLines.Add(MakeItemLine<ExpenseLineBody>(
                                line, "expense", line.Quantity, line.UnitPrice,
                                line.InventoryItemReference, line.JobReference, index));
                            expenseLineCount++;
                        }
                    }
                    if (recoveredOnThisPayment)
                    {
                        paymentsWithRecoveredExpenseLines++;
                    }

                    // Checks entered in Sage's Write Checks window never reach
                    // ApplyToExpenseLines; read their distribution from the
                    // payment's domain rows instead (see WriteCheckLines).
                    if (body.ExpenseLines.Count == 0 && usedInvoiceLines.Count == 0)
                    {
                        timer.Stage("lines WriteCheckRows");
                        var checkLines = WriteCheckLines.Read(payment);
                        if (checkLines == null)
                        {
                            writeCheckReadFailures++;
                        }
                        else if (checkLines.Count > 0)
                        {
                            writeCheckPayments++;
                            foreach (var line in checkLines)
                            {
                                body.ExpenseLines.Add(new ExpenseLineBody
                                {
                                    ID = line.Key.HasValue ? line.Key.Value.ToString() : null,
                                    LineType = "expense",
                                    AccountID = index.ResolveGuid(line.Account),
                                    Amount = line.Amount,
                                    Description = line.Description,
                                    Quantity = line.Quantity,
                                    UnitPrice = line.UnitPrice,
                                    InventoryItemGuid = line.InventoryItem.HasValue ? line.InventoryItem.Value.ToString() : null,
                                });
                                writeCheckLines++;
                                expenseLineCount++;
                            }
                        }
                    }

                    timer.Stage("lines ApplyToInvoiceLines");
                    if (payment.ApplyToInvoiceLines != null)
                    {
                        foreach (PaymentInvoiceLine line in payment.ApplyToInvoiceLines)
                        {
                            if (line == null || line.IsUsed)
                            {
                                continue;
                            }
                            unusedInvoiceLines++;
                            if (UnusedInvoiceLineHasAmount(line))
                            {
                                unusedInvoiceWithAmount++;
                            }
                        }
                    }
                    foreach (var line in usedInvoiceLines)
                    {
                        var reference = resolveReference.Value(line.InvoiceReference);
                        var lineBody = new PaymentAppliedInvoiceLineBody
                        {
                            LineType = "appliedToBill",
                            AmountPaid = line.AmountPaid,
                            DiscountAmount = line.DiscountAmount,
                            DiscountAccountID = index.Resolve(line.DiscountAccountReference),
                            InvoiceGuid = ReferenceIndex.GuidOf(reference),
                            ReferencedTransactionType = applications.ReferenceType(reference),
                            JobGuid = ReferenceIndex.GuidOf(line.JobReference),
                        };
                        MapLineBase(lineBody, line, index);
                        body.InvoiceLines.Add(lineBody);
                        invoiceLineCount++;
                    }

                    results.Add(body);
                    timer.Stage("transaction enumeration MoveNext()");
                }

                foreach (var advance in advances)
                {
                    string guid = ReferenceIndex.GuidOf(advance.Key);
                    if (!applications.InWindow(advance, guid, after, before, includeMissingTimestamps)) continue;
                    var activity = applications.For(guid);
                    var body = new ExpenseBody
                    {
                        VendorID = index.Resolve(advance.VendorReference),
                        PartyGuid = ReferenceIndex.GuidOf(advance.VendorReference),
                        AccountGuid = ReferenceIndex.GuidOf(advance.AccountReference),
                        TransactionKind = "prepayment",
                        AmountRemaining = advance.AmountRemaining,
                        FundingAccount = advance.FundingAccount,
                        DateSent = DateOnly(advance.DateSent),
                        IsElectronicPayment = advance.IsElectronicPayment,
                        MainAddress = MapAddress(advance.MainAddress),
                        PrepaymentLines = MapCashLines(advance.AdvancePaymentLines, "vendorPrepayment", index),
                        Applications = activity,
                        InvoiceLines = activity.SelectMany(application => application.Lines
                            .Where(line => line.AllocatedAmount.HasValue)
                            .Select(line => new PaymentAppliedInvoiceLineBody
                            {
                                ID = line.ID,
                                InvoiceGuid = line.TransactionGuid,
                                ReferencedTransactionType = line.TransactionType,
                                AmountPaid = line.AllocatedAmount.Value,
                                AllocatedAt = application.Date,
                                LineType = "prepaymentAllocation",
                            })).ToList(),
                    };
                    MapTransactionHeader(body, advance, index);
                    results.Add(body);
                }

                LogFilterOutcome("EXPENSES", total, withoutTimestamp, results.Count, after, before, includeMissingTimestamps);
                global::Sage50Connector.Program.WriteToFile(
                    "EXPENSES: " + expenseLineCount + " expense line(s) and "
                        + invoiceLineCount + " applied-to-bill line(s) across "
                        + results.Count + " payment(s).");
                global::Sage50Connector.Program.WriteToFile(
                    "EXPENSES unused lines: unusedExpenseLines=" + unusedExpenseLines
                        + " unusedExpenseWithAccountOrAmount=" + unusedExpenseWithAccountOrAmount
                        + " recoveredUnusedExpenseLines=" + recoveredUnusedExpenseLines
                        + " paymentsWithRecoveredExpenseLines=" + paymentsWithRecoveredExpenseLines
                        + " unusedInvoiceLines=" + unusedInvoiceLines
                        + " unusedInvoiceWithAmount=" + unusedInvoiceWithAmount + ".");
                global::Sage50Connector.Program.WriteToFile(
                    "EXPENSES write-check lines: paymentsWithWriteCheckLines=" + writeCheckPayments
                        + " writeCheckLines=" + writeCheckLines
                        + " writeCheckReadFailures=" + writeCheckReadFailures + ".");
                timer.Complete(results.Count);
                return results;
            }
        }

        /// <summary>
        /// Customer receipts — accounts receivable payments. Sage's Receipt is
        /// the AR twin of Payment: ApplyToInvoiceLines settle existing sales
        /// invoices, ApplyToSalesLines are cash sales on the receipt itself.
        /// Both collections are reported so a mapper can keep invoice payments
        /// (linked invoices) without inventing sales-receipt handling.
        /// </summary>
        public List<InvoicePaymentBody> GetInvoicePayments(
            string companyName,
            string updatedAt = null,
            string updatedBefore = null,
            bool includeMissingTimestamps = true)
        {
            var results = new List<InvoicePaymentBody>();
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return results;
            }

            DateTime? after = ParseCutoff(updatedAt);
            DateTime? before = ParseCutoff(updatedBefore);
            using (var timer = new ReadTimer("INVOICE_PAYMENTS"))
            {
                ReferenceIndex index = BuildReferenceIndex(accounts: true, customers: true, vendors: false, timer: timer);
                timer.Mark("reference index built");
                timer.Stage("transaction Load()");
                timer.Mark("Sage Load() starting");

                var receipts = CompanyManager.Instance.CurrentCompany.Factories.ReceiptFactory.List();
                receipts.Load();
                var advanceList = CompanyManager.Instance.CurrentCompany.Factories.AdvanceReceiptFactory.List();
                advanceList.Load();
                var advances = advanceList.ToList();
                var applications = new PrepaymentApplications(
                    advances.Select(advance => ReferenceIndex.GuidOf(advance.Key)), typeof(SalesInvoice), typeof(AdvanceReceipt));
                var refundIds = new Lazy<HashSet<string>>(() =>
                    TransactionIds(LoadCustomerRefunds(CompanyManager.Instance.CurrentCompany)));
                timer.Mark("Sage Load() returned");
                timer.Stage("transaction enumeration MoveNext()");

                int total = 0;
                int withoutTimestamp = 0;
                int invoiceLineCount = 0;
                int salesLineCount = 0;
                foreach (Receipt receipt in receipts)
                {
                    total++;
                    timer.Tick();
                    if (applications.IsAdvance(receipt.Key)) continue;
                    bool changed = InModifiedWindow(receipt.LastSavedAt, after, before, includeMissingTimestamps);
                    if (!changed && !applications.HasAdvances) continue;
                    var usedInvoiceLines = UsedLines(receipt.ApplyToInvoiceLines).ToList();
                    if (applications.HasAdvances)
                    {
                        applications.Add(receipt, usedInvoiceLines.Select(line =>
                            applications.Map(line, line.InvoiceReference, line.AmountPaid, line.DiscountAmount)).ToList());
                    }
                    if (!HasTimestamp(receipt.LastSavedAt))
                    {
                        withoutTimestamp++;
                    }
                    if (!changed)
                    {
                        timer.Stage("transaction enumeration MoveNext()");
                        continue;
                    }

                    var body = new InvoicePaymentBody
                    {
                        CustomerID = index.Resolve(receipt.CustomerReference),
                        TransactionKind = applications.IsNonCashSettlement(receipt, usedInvoiceLines.Select(line => line.InvoiceReference), refundIds)
                            ? "nonCashSettlement" : null,
                        ReceiptNumber = receipt.ReceiptNumber,
                        PaymentMethod = receipt.PaymentMethod,
                        DepositTicketID = receipt.DepositTicketID,
                        SalesTaxAmount = receipt.SalesTaxAmount,
                        DiscountAccountID = index.Resolve(receipt.DiscountAccountReference),
                        SalesRepresentativeGuid = ReferenceIndex.GuidOf(receipt.SalesRepresentativeReference),
                        SalesTaxCodeGuid = ReferenceIndex.GuidOf(receipt.SalesTaxCodeReference),
                        MainAddress = MapAddress(receipt.MainAddress),
                    };
                    MapTransactionHeader(body, receipt, index);

                    timer.Stage("lines ApplyToInvoiceLines");
                    foreach (var line in usedInvoiceLines)
                    {
                        var lineBody = new ReceiptAppliedInvoiceLineBody
                        {
                            LineType = "appliedToInvoice",
                            AmountPaid = line.AmountPaid,
                            DiscountAmount = line.DiscountAmount,
                            DiscountAccountID = index.Resolve(line.DiscountAccountReference),
                            InvoiceGuid = ReferenceIndex.GuidOf(line.InvoiceReference),
                            ReferencedTransactionType = applications.ReferenceType(line.InvoiceReference),
                            JobGuid = ReferenceIndex.GuidOf(line.JobReference),
                        };
                        MapLineBase(lineBody, line, index);
                        body.InvoiceLines.Add(lineBody);
                        invoiceLineCount++;
                    }

                    timer.Stage("lines ApplyToSalesLines");
                    if (receipt.ApplyToSalesLines != null)
                    {
                        foreach (ReceiptSalesLine line in receipt.ApplyToSalesLines)
                        {
                            if (!IsRealLine(line))
                            {
                                continue;
                            }
                            body.SalesLines.Add(MakeItemLine<ReceiptSalesLineBody>(
                                line, "sales", line.Quantity, line.UnitPrice,
                                line.InventoryItemReference, line.JobReference, index));
                            salesLineCount++;
                        }
                    }

                    results.Add(body);
                    timer.Stage("transaction enumeration MoveNext()");
                }

                foreach (var advance in advances)
                {
                    string guid = ReferenceIndex.GuidOf(advance.Key);
                    if (!applications.InWindow(advance, guid, after, before, includeMissingTimestamps)) continue;
                    var activity = applications.For(guid);
                    var body = new InvoicePaymentBody
                    {
                        CustomerID = index.Resolve(advance.CustomerReference),
                        PartyGuid = ReferenceIndex.GuidOf(advance.CustomerReference),
                        AccountGuid = ReferenceIndex.GuidOf(advance.AccountReference),
                        TransactionKind = "prepayment",
                        AmountRemaining = advance.AmountRemaining,
                        PaymentMethod = advance.PaymentMethod,
                        MainAddress = MapAddress(advance.MainAddress),
                        PrepaymentLines = MapCashLines(advance.AdvanceReceiptLines, "customerPrepayment", index),
                        Applications = activity,
                        InvoiceLines = activity.SelectMany(application => application.Lines
                            .Where(line => line.AllocatedAmount.HasValue)
                            .Select(line => new ReceiptAppliedInvoiceLineBody
                            {
                                ID = line.ID,
                                InvoiceGuid = line.TransactionGuid,
                                ReferencedTransactionType = line.TransactionType,
                                AmountPaid = line.AllocatedAmount.Value,
                                AllocatedAt = application.Date,
                                LineType = "prepaymentAllocation",
                            })).ToList(),
                    };
                    MapTransactionHeader(body, advance, index);
                    results.Add(body);
                }

                LogFilterOutcome("INVOICE_PAYMENTS", total, withoutTimestamp, results.Count, after, before, includeMissingTimestamps);
                global::Sage50Connector.Program.WriteToFile(
                    "INVOICE_PAYMENTS: " + invoiceLineCount + " applied-to-invoice line(s) and "
                        + salesLineCount + " sales line(s) across "
                        + results.Count + " receipt(s).");
                timer.Complete(results.Count);
                return results;
            }
        }

        /// <summary>
        /// Employees. Sage has no LastSavedAt on this entity, so the cutoff is
        /// ignored and every sync re-sends the full list. The record is short —
        /// id, name, email, inactive, sales-rep flag, first phone — and is
        /// enough for HRIS mapping of sales reps and basic staff.
        /// </summary>
        public List<ChartofEmployee> GetEmployees(string companyName, string updatedAt = null)
        {
            var results = new List<ChartofEmployee>();
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return results;
            }

            // Employees have no LastSavedAt; updatedAt is deliberately unused.
            var employees = CompanyManager.Instance.CurrentCompany.Factories.EmployeeFactory.List();
            employees.Load();

            foreach (Employee employee in employees)
            {
                string phone = null;
                if (employee.PhoneNumbers != null && employee.PhoneNumbers.Count > 0)
                {
                    PhoneNumber first = employee.PhoneNumbers[0];
                    if (first != null && !string.IsNullOrEmpty(first.Number))
                    {
                        phone = first.Number;
                    }
                }

                results.Add(new ChartofEmployee
                {
                    ID = employee.ID,
                    Name = employee.Name,
                    Email = employee.Email,
                    IsInactive = employee.IsInactive,
                    IsSalesRepresentative = employee.IsSalesRepresentative,
                    Phone = phone,
                });
            }

            global::Sage50Connector.Program.WriteToFile(
                "EMPLOYEES: Sage returned " + results.Count + " employee(s).");
            return results;
        }

        #endregion

        public List<GlTransactionBody> GetTransactions(
            string companyName,
            string startDate = null,
            string endDate = null)
        {
            string credentialPath = Path.Combine(
                ConnectorConfig.ConfigDirectory, "diagnostics", "sage-com-credential.xml");

            string guid = Program.CompanyGuid;
            var transactions = GeneralLedgerExporter.ExportTransactions(
                companyName, guid, startDate, endDate, credentialPath);

            global::Sage50Connector.Program.WriteToFile(
                "TRANSACTIONS: COM exporter returned " + transactions.Count + " GL transaction(s).");

            return transactions;
        }

        public List<ChartofVendor> GetVendors(
            string companyName,
            string updatedAt = null,
            string updatedBefore = null,
            bool includeMissingTimestamps = true)
        {
            EnsureCompanyConnected(companyName);
            if (!CurrentCompanyDesconnected)
            {
                VendorList vendorList = CompanyManager.Instance.CurrentCompany.Factories.VendorFactory.List();
                vendorList.Load();

                DateTime? after = ParseCutoff(updatedAt);
                DateTime? before = ParseCutoff(updatedBefore);

                int totalFromSage = 0;
                int withoutTimestamp = 0;
                List<ChartofVendor> chartofVendors = new List<ChartofVendor>();
                foreach (var vendor in vendorList)
                {
                    totalFromSage++;
                    if (!HasTimestamp(vendor.LastSavedAt))
                    {
                        withoutTimestamp++;
                    }

                    if (InModifiedWindow(vendor.LastSavedAt, after, before, includeMissingTimestamps))
                    {
                        chartofVendors.Add(new ChartofVendor
                        {
                            AccountNumber = vendor.AccountNumber,
                            ID = vendor.ID,
                            Name = vendor.Name,
                            Email = vendor.Email,
                            TaxIDNumber = vendor.TaxIDNumber,
                            WebSiteURL = vendor.WebSiteURL,
                            // Map other fields as necessary
                        });
                    }
                }

                LogFilterOutcome("VENDORS", totalFromSage, withoutTimestamp, chartofVendors.Count, after, before, includeMissingTimestamps);
                return chartofVendors;
            }
            return new List<ChartofVendor>();
        }

        public List<ChartofCustomer> GetCustomers(
            string companyName,
            string updatedAt = null,
            string updatedBefore = null,
            bool includeMissingTimestamps = true)
        {
            EnsureCompanyConnected(companyName);
            if (!CurrentCompanyDesconnected)
            {
                CustomerList customerList = CompanyManager.Instance.CurrentCompany.Factories.CustomerFactory.List();
                customerList.Load();

                DateTime? after = ParseCutoff(updatedAt);
                DateTime? before = ParseCutoff(updatedBefore);

                int totalFromSage = 0;
                int withoutTimestamp = 0;
                List<ChartofCustomer> chartofCustomers = new List<ChartofCustomer>();
                foreach (var customer in customerList)
                {
                    totalFromSage++;
                    if (!HasTimestamp(customer.LastSavedAt))
                    {
                        withoutTimestamp++;
                    }

                    if (InModifiedWindow(customer.LastSavedAt, after, before, includeMissingTimestamps))
                    {
                        chartofCustomers.Add(new ChartofCustomer
                        {
                            ID = customer.ID,
                            Name = customer.Name,
                            Email = customer.Email,
                            AccountNumber = customer.AccountNumber,
                            WebSiteURL = customer.WebSiteURL,

                            // Map other fields as necessary
                        });
                    }
                }

                LogFilterOutcome("CUSTOMERS", totalFromSage, withoutTimestamp, chartofCustomers.Count, after, before, includeMissingTimestamps);
                return chartofCustomers;
            }
            return new List<ChartofCustomer>();
        }
        public Vendor GetVendor(string companyName, string id)
        {
            return GetEntityFromPath<Vendor>(companyName, "CompanyManager.Instance.CurrentCompany.Factories.VendorFactory.List()", id);
        }

        public bool UpdateVendor(string companyName, Vendor vendor)
        {
            return false;
        }

        /// <summary>
        /// Applies the supplied fields to an existing vendor and returns it as
        /// Sage holds it afterwards.
        ///
        /// Only fields actually present on the request are written — a null means
        /// "not supplied", not "clear this". Sage's own ID is immutable, so it is
        /// the lookup key rather than something we can set.
        /// </summary>
        public VendorBody UpdateVendor(string companyName, string vendorId, VendorBody changes)
        {
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return null;
            }

            var vendorList = CompanyManager.Instance.CurrentCompany.Factories.VendorFactory.List();
            vendorList.Load();
            var vendor = vendorList.FirstOrDefault(v => v.ID == vendorId);
            if (vendor == null)
            {
                throw new InvalidOperationException("No vendor with ID '" + vendorId + "' in company '" + companyName + "'.");
            }

            if (changes.Name != null) vendor.Name = changes.Name;
            if (changes.Email != null) vendor.Email = changes.Email;
            if (changes.TaxIDNumber != null) vendor.TaxIDNumber = changes.TaxIDNumber;
            if (changes.WebSiteURL != null) vendor.WebSiteURL = changes.WebSiteURL;
            if (changes.AccountNumber != null) vendor.AccountNumber = changes.AccountNumber;

            vendor.Save();

            return new VendorBody
            {
                AccountNumber = vendor.AccountNumber,
                ID = vendor.ID,
                Name = vendor.Name,
                Email = vendor.Email,
                TaxIDNumber = vendor.TaxIDNumber,
                WebSiteURL = vendor.WebSiteURL,
            };
        }

        /// <summary>
        /// Deletes a vendor.
        ///
        /// Sage refuses to delete a vendor that has activity against it, which
        /// surfaces as an exception from Delete() — that is a legitimate outcome
        /// to report back, not something to swallow.
        /// </summary>
        public bool DeleteVendor(string companyName, string vendorId)
        {
            EnsureCompanyConnected(companyName);
            if (CurrentCompanyDesconnected)
            {
                return false;
            }

            var vendorList = CompanyManager.Instance.CurrentCompany.Factories.VendorFactory.List();
            vendorList.Load();
            var vendor = vendorList.FirstOrDefault(v => v.ID == vendorId);
            if (vendor == null)
            {
                // Already gone. Rutter's copy should still be removed, so this is
                // success rather than an error.
                return false;
            }

            vendor.Delete();
            return true;
        }

        public ChartofAccount CreateAccount(string companyName, ChartofAccount account)
        {
            EnsureCompanyConnected(companyName);
            if (!CurrentCompanyDesconnected)
            {
                var accountFactory = CompanyManager.Instance.CurrentCompany.Factories.AccountFactory;
                var newAccount = accountFactory.Create();
                newAccount.ID = account.ID;
                newAccount.Description = account.Description;
                newAccount.Classification = (AccountClassification)Enum.Parse(typeof(AccountClassification), account.Classification);
                newAccount.IsInactive = account.IsInactive;
                newAccount.Save();
                return account;
            }
            return null;
        }
        public VendorBody CreateVendor(string companyName, VendorBody vendorBody)
        {
            EnsureCompanyConnected(companyName);
            if (!CurrentCompanyDesconnected)
            {
                var vendorFactory = CompanyManager.Instance.CurrentCompany.Factories.VendorFactory;
                var newVendor = vendorFactory.Create();
                newVendor.ID = vendorBody.ID;
                newVendor.Name = vendorBody.Name;
                newVendor.Email = vendorBody.Email;

                //newVendor.ExpenseAccountReference = vendorBody.ExpenseAccountReference;
                try
                {
                    newVendor.Save(); // Save the vendor to Sage 50

                    // Creating a ChartofVendor instance to return
                    var createdVendor = new VendorBody
                    {
                        AccountNumber = newVendor.AccountNumber,
                        ID = newVendor.ID,
                        Name = newVendor.Name,
                        Email = newVendor.Email,
                        TaxIDNumber = newVendor.TaxIDNumber,
                        WebSiteURL = newVendor.WebSiteURL
                    };

                    return createdVendor;
                }
                catch (Exception ex)
                {
                    Console.WriteLine(DateTime.Now + ": Error saving Vendor in Sage 50: " + ex.Message);
                    throw; // Optionally rethrow the exception to handle it further up the call stack
                };
            }
            return null;
        }

        public VendorBody GetVendorById(string companyName, string vendorId)
        {
            EnsureCompanyConnected(companyName);
            if (!CurrentCompanyDesconnected)
            {
                var vendorFactory = CompanyManager.Instance.CurrentCompany.Factories.VendorFactory;
                var vendors = vendorFactory.List();
                // Load() is not optional: the list is lazy, so without it the
                // enumeration is empty and every lookup returns null. That made
                // ID_FETCH always answer "not found", and made CREATE fail to read
                // back the vendor it had just written — leaving the record in Sage
                // but the job unreported, so a retry then hit a duplicate key.
                vendors.Load();

                // Find the vendor with the matching ID
                var vendor = vendors.FirstOrDefault(v => v.ID == vendorId);
                if (vendor != null)
                {
                    return new VendorBody
                    {
                        AccountNumber = vendor.AccountNumber,
                        ID = vendor.ID,
                        Name = vendor.Name,
                        Email = vendor.Email,
                        TaxIDNumber = vendor.TaxIDNumber,
                        WebSiteURL = vendor.WebSiteURL,
                    };
                }
            }
            return null;
        }
        public T GetEntityFromPath<T>(string companyName, string path, string id = null)
        {
            EnsureCompanyConnected(companyName);
            if (!CurrentCompanyDesconnected)
            {
                var entityList = GetListFromPath(path);
                if(entityList != null)
                {
                    var filter = FilterExpression.Equal(FilterExpression.Property("ID"), FilterExpression.Constant(id));
                    var modifiers = LoadModifiers.Create();
                    modifiers.Filters = filter;
                    entityList.Load(modifiers);
                    foreach(var entity in entityList)
                    {
                        return (T)entity;
                    }

                }
            }
            return default;
        }
        public List<T> GetEntitiesFromPath<T>(string companyName, string path, string updatedAt = null)
        {
            EnsureCompanyConnected(companyName);
            if (!CurrentCompanyDesconnected)
            {
                var entityList = GetListFromPath(path);
                return entityList;
            }
            return new List<T>();
        }

        private dynamic GetListFromPath(string path)
        {
            var parts = path.Split('.');
            object currentObject = typeof(CompanyManager); // Start with the CompanyManager type for static access

            foreach (var part in parts)
            {
                if (part.Contains("()"))
                {
                    var methodName = part.TrimEnd('(', ')');
                    MethodInfo methodInfo = currentObject is Type ? ((Type)currentObject).GetMethod(methodName) : currentObject.GetType().GetMethod(methodName);

                    if (methodInfo == null)
                    {
                        throw new Exception($"Method {methodName} not found on {(currentObject is Type ? ((Type)currentObject).FullName : currentObject.GetType().FullName)}");
                    }

                    currentObject = methodInfo.Invoke(currentObject is Type ? null : currentObject, null);
                }
                else
                {
                    // It's a property or the initial class
                    if (currentObject == typeof(CompanyManager))
                    {
                        // If it's the first part, it's a static class
                        string currentNamespace = "Sage50Connector.Helpers";
                        string typeName = $"{currentNamespace}.{part}";

                        Type type = Type.GetType(typeName);

                        if (type == null)
                        {
                            throw new Exception($"Type {typeName} not found.");
                        }

                        currentObject = type.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
                        if (currentObject == null)
                        {
                            throw new Exception($"Static instance property not found for type {typeName}.");
                        }
                    }
                    else
                    {
                        // Otherwise, it's a property
                        PropertyInfo property = currentObject.GetType().GetProperty(part);

                        if (property == null)
                        {
                            throw new Exception($"Property {part} not found on {currentObject.GetType().FullName}.");
                        }

                        currentObject = property.GetValue(currentObject);
                        if (currentObject == null)
                        {
                            throw new Exception($"Property {part} returned null on {currentObject.GetType().FullName}.");
                        }
                    }
                }
            }

            return currentObject;
        }
        public void EnsureCompanyConnected(string companyName)
        {
            if (CurrentCompanyDesconnected)
            {
                var errorMessage = OpenCompany(companyName);
                if (CurrentCompanyDesconnected)
                {
                    throw new InvalidOperationException($"Error: {errorMessage}. Company is disconnected.");
                }
            }
        }

    }
}
