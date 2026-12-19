using System.Text.Json;
using Connector.Core.Configuration;

namespace Connector.Core;

// Contrats d'extension : un « référentiel » (Sage, plus tard un autre ERP) et des « canaux » (WooCommerce,
// Shopify, ShippingBo...) sont des plugins que l'hôte assemble d'après la configuration.
// Chaque plugin expose seulement ce qu'il sait faire : les ports non pris en charge restent null.

/// <summary>Ce que reçoit une fabrique pour construire son adaptateur.</summary>
/// <param name="Company">Nom de la société (pour les messages).</param>
/// <param name="Settings">Section « Settings » du plugin dans la configuration : propre à chaque plugin.</param>
/// <param name="DryRun">Simulation : un adaptateur ne doit alors ouvrir aucune connexion d'écriture.</param>
public sealed record AdapterContext(
    string Company,
    JsonElement Settings,
    ArticleFlowConfig Articles,
    CustomerFlowConfig Customers,
    OrderFlowConfig Orders,
    bool DryRun)
{
    /// <summary>Lit les Settings du plugin dans le type de configuration qui lui est propre.</summary>
    public T Bind<T>() where T : new() => SettingsBinder.Bind<T>(Settings);
}

/// <summary>Base des adaptateurs : libère proprement les ressources du plugin (clients HTTP, connexions COM...).</summary>
public abstract class AdapterBase : IDisposable
{
    private readonly List<IDisposable> _owned = new();

    protected T Own<T>(T disposable) where T : IDisposable
    {
        _owned.Add(disposable);
        return disposable;
    }

    public void Dispose()
    {
        // Ordre inverse de création.
        for (var i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
        _owned.Clear();
    }
}

/// <summary>Le système de référence (ERP) : source des articles et clients, destination des commandes.</summary>
public sealed class ReferentialAdapter : AdapterBase
{
    public IProductSource? Products { get; init; }
    public ICustomerSource? Customers { get; init; }
    public IReferentialLookup? Lookup { get; init; }
    public IOrderSink? Orders { get; init; }
    public IPaymentModeSource? PaymentModes { get; init; }
    public ISettlementLookup? Settlements { get; init; }
    public IInvoiceSource? Invoices { get; init; }

    /// <summary>Test de la connexion d'écriture (diagnostic), si le référentiel en a une.</summary>
    public IConnectionProbe? Probe { get; init; }

    /// <summary>Contrôle des données nécessaires (présentes ou absentes) dans le référentiel, si le plugin le propose.</summary>
    public ISetupCheck? SetupCheck { get; init; }

    /// <summary>Création des éléments indispensables manquants (bouton « Créer les éléments manquants »), si le plugin le propose.</summary>
    public IPrerequisiteWriter? Prerequisites { get; init; }

    public ReferentialAdapter Owning(params IDisposable[] disposables)
    {
        foreach (var d in disposables) Own(d);
        return this;
    }
}

/// <summary>Une boutique ou une plateforme de commandes : destination des articles et clients, source des commandes.</summary>
public sealed class ChannelAdapter : AdapterBase
{
    public IProductPublisher? Products { get; init; }
    public ICustomerPublisher? Customers { get; init; }
    public IOrderSource? Orders { get; init; }
    public IPaymentMethodSource? PaymentMethods { get; init; }
    public IPaymentStatusSink? PaymentStatus { get; init; }

    /// <summary>Contrôle des droits et données nécessaires côté boutique, si le plugin le propose.</summary>
    public ISetupCheck? SetupCheck { get; init; }

    public ChannelAdapter Owning(params IDisposable[] disposables)
    {
        foreach (var d in disposables) Own(d);
        return this;
    }
}

public interface IReferentialFactory
{
    /// <summary>Identifiant utilisé dans la configuration (par exemple « sage100c »).</summary>
    string Type { get; }
    ReferentialAdapter Create(AdapterContext context);
}

public interface IChannelFactory
{
    /// <summary>Identifiant utilisé dans la configuration (par exemple « woocommerce », « shopify »). Sert aussi de clé de plateforme dans les correspondances.</summary>
    string Type { get; }
    ChannelAdapter Create(AdapterContext context);
}
