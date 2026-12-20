using Connector.Core;
using Sage.Models;
using Sage.ObjetsMetiers;
using Sage.Sql;

namespace Sage.Referential;

/// <summary>Plugin référentiel Sage 100c : Referential.Type = "sage100c". Lecture en SQL, écriture par Objets métiers.</summary>
public sealed class SageReferentialFactory : IReferentialFactory
{
    public string Type => "sage100c";

    public ReferentialAdapter Create(AdapterContext context)
    {
        var sage = context.Bind<SageConfig>();
        if (string.IsNullOrWhiteSpace(sage.SqlConnectionString))
            throw new InvalidDataException($"{context.Company} : Referential.Settings.SqlConnectionString est obligatoire (sage100c).");

        var connections = new SqlServerConnectionFactory(sage.SqlConnectionString);

        var details = new ArticleDetailsReader(connections);

        // En simulation, aucun accès aux Objets métiers : la lecture peut être validée sur un poste sans Sage installé.
        IOrderSink? sink = null;
        SageObjetsMetiersWriter? writer = null;
        if (context.Orders.Enabled)
        {
            if (context.DryRun) sink = new DryRunSink();
            else sink = writer = new SageObjetsMetiersWriter(sage, context.Orders) { ResolveVariant = details.ResolveSku, LevyOf = r => details.GetLevy(r, context.Articles.CatCompta) };
        }

        var adapter = new ReferentialAdapter
        {
            Products = new SageProductSource(new ArticleReader(connections), new StockReader(connections), context.Articles, details,
                [context.Orders.ShippingArticleRef, context.Orders.FeeArticleRef]),
            Customers = new SageCustomerSource(new CustomerReader(connections), context.Customers),
            Lookup = new SageLookup(connections),
            Orders = sink,
            Probe = writer,
            Prerequisites = writer,
            SetupCheck = new SageSetupCheck(connections, sage, context.Articles, context.Orders),
            // Lecture seule : modes de règlement, suivi des règlements des factures, factures et leur PDF.
            PaymentModes = new SagePaymentModeSource(connections, sage),
            Settlements = new SageSettlementLookup(connections, sage),
            Invoices = string.Equals(sage.InvoiceFile.Mode, "None", StringComparison.OrdinalIgnoreCase)
                ? null
                : new SageInvoiceSource(connections, sage)
        };
        if (writer is not null) adapter.Owning(writer);
        return adapter;
    }

    private sealed class DryRunSink : IOrderSink
    {
        public Task<OrderSinkResult> CreateOrderAsync(OrderSinkRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("Écriture dans le référentiel appelée en mode simulation (ne doit pas arriver).");
    }
}
