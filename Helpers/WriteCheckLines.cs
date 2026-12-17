using Sage.Peachtree.API;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace Sage50Connector.Helpers
{
    /// <summary>
    /// A distribution row of a check entered in Sage's Write Checks window.
    /// </summary>
    internal sealed class WriteCheckLine
    {
        public Guid? Key;
        public Guid? Account;
        public Guid? InventoryItem;
        public decimal Amount;
        public decimal Quantity;
        public decimal UnitPrice;
        public string Description;
    }

    /// <summary>
    /// Sage 50 stores a check entered in the Write Checks window as a Payment, but
    /// the public SDK never returns its distribution: Payment.ApplyToExpenseLines
    /// only surfaces rows the domain layer typed as PaymentExpenseLine, which the
    /// Payments window writes (JournalRowEx CashDisbursementExpensesRow). Write
    /// Checks rows (JournalRowEx WriteCheckRow) load as plain
    /// CashDisbursementDetail, so ApplyToExpenseLines is empty even though the
    /// rows exist and post to the GL (FatPipe check #12571, Pylon #14958).
    ///
    /// The rows are reachable through the payment's own domain entity
    /// (Payment.MyDomainEntity.CashDisbursementDetails). That member is not public
    /// SDK surface, so every step is reflection that degrades to "no lines" rather
    /// than failing the read, and callers count the failures.
    /// Verified against Sage.Peachtree.API 2026.1.0.207 on the lab VM.
    /// </summary>
    internal static class WriteCheckLines
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>
        /// The Write Checks distribution rows of a payment. Rows already exposed
        /// through ApplyToExpenseLines or ApplyToInvoiceLines (domain subclasses
        /// PaymentExpenseLine / PaymentInvoiceLine) are never returned, so this
        /// cannot double count a Payments-window payment. Returns null when the
        /// domain layer could not be read.
        /// </summary>
        public static List<WriteCheckLine> Read(Payment payment)
        {
            try
            {
                object domain = Get(payment, "MyDomainEntity");
                var details = Get(domain, "CashDisbursementDetails") as IEnumerable;
                if (details == null)
                {
                    return null;
                }

                var lines = new List<WriteCheckLine>();
                foreach (object detail in details)
                {
                    if (detail == null || detail.GetType().Name != "CashDisbursementDetail")
                    {
                        continue;
                    }
                    // Sage's own expense test: RowNumber > 0 (row 0 is the cash
                    // side), RowType Normal, and not linked to another transaction.
                    if (!(Get(detail, "IsExpenseLine") is bool) || !(bool)Get(detail, "IsExpenseLine"))
                    {
                        continue;
                    }

                    lines.Add(new WriteCheckLine
                    {
                        Key = GuidOf(Get(detail, "Key")),
                        Account = GuidOf(Get(detail, "AccountReference")),
                        InventoryItem = GuidOf(Get(detail, "InventoryItemReference")),
                        Amount = DecimalOf(Get(detail, "Amount")),
                        Quantity = DecimalOf(Get(detail, "Quantity")),
                        UnitPrice = DecimalOf(Get(detail, "UnitPrice")),
                        Description = Get(detail, "Description") as string,
                    });
                }
                return lines;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static object Get(object target, string name)
        {
            if (target == null)
            {
                return null;
            }
            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                PropertyInfo property = type.GetProperty(name, Instance | BindingFlags.DeclaredOnly);
                if (property != null && property.GetIndexParameters().Length == 0)
                {
                    return property.GetValue(target, null);
                }
            }
            return null;
        }

        private static Guid? GuidOf(object reference)
        {
            object value = Get(reference, "Guid");
            if (!(value is Guid))
            {
                return null;
            }
            var guid = (Guid)value;
            return guid == Guid.Empty ? (Guid?)null : guid;
        }

        private static decimal DecimalOf(object value)
        {
            return value is decimal ? (decimal)value : 0m;
        }
    }
}
