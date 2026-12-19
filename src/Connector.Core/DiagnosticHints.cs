namespace Connector.Core;

/// <summary>Aide associée à un contrôle en erreur ou en avertissement : code (renvoie au catalogue de la documentation), cause probable, correction.</summary>
public sealed record DiagnosticHint(string Code, string Cause, string Fix);

/// <summary>
/// Catalogue des aides du diagnostic. Chaque règle reconnaît un contrôle (et au besoin un motif du détail) et donne la cause
/// probable et la marche à suivre. Les codes sont repris dans le catalogue des erreurs de la documentation (docs/Guide.html).
/// </summary>
public static class DiagnosticHints
{
    private sealed record Rule(string Code, string Check, string? Contains, string Cause, string Fix);

    // Ordre important : la première règle qui correspond l'emporte (les plus précises d'abord).
    private static readonly Rule[] Rules =
    {
        // ---- Configuration (tous contrôles)
        new("CONFIG-ENV", "", "Variable d'environnement introuvable",
            "Un réglage renvoie à une variable d'environnement (env:NOM) qui n'existe pas pour le compte qui exécute le connecteur.",
            "Créez la variable pour ce compte (variables d'environnement système de préférence), ou saisissez la valeur directement dans « Mise en service »."),

        new("CONFIG-SECRET", "", "Secret chiffré illisible",
            "Un mot de passe ou une clé a été chiffré sur un autre poste : Windows ne permet de le lire que sur le poste où il a été enregistré.",
            "Ouvrez « Mise en service » sur ce poste, ressaisissez le mot de passe ou la clé, puis Enregistrer."),

        // ---- Sage : Objets métiers
        new("OM-3706", "Sage : Objets métiers", "3706",
            "Les Objets métiers ne trouvent pas le pilote d'accès à SQL Server attendu par cette version de Sage (erreur ADO « fournisseur introuvable »).",
            "Installez le connecteur sur le serveur Sage ou sur un poste où Sage 100c s'ouvre déjà. Sinon, installez sur ce poste les mêmes pilotes SQL Server que sur le serveur (Programmes et fonctionnalités : « OLE DB Driver », « Native Client »)."),
        new("OM-SQL", "Sage : Objets métiers", "SQL Server",
            "Les Objets métiers n'atteignent pas le serveur SQL de Sage (service SQL arrêté, ou nom de serveur enregistré dans le fichier .gcm/.mae incorrect).",
            "Sur le serveur Sage, ouvrez « Services » et vérifiez que « SQL Server (…) » est démarré (type de démarrage Automatique). Vérifiez ensuite que Sage 100 s'ouvre normalement sur ce poste."),
        new("OM-SSPI", "Sage : Objets métiers", "SSPI",
            "Sage 100c se connecte à SQL Server avec le compte Windows qui exécute le connecteur ; ce compte n'est pas reconnu par le serveur SQL.",
            "En domaine : faites tourner la tâche sous un compte du domaine ayant accès à la base. Hors domaine : créez le même compte local (même nom, même mot de passe) sur ce poste et sur le serveur, ou installez le connecteur sur le serveur Sage."),
        new("OM-LOGIN", "Sage : Objets métiers", "mot de passe",
            "L'utilisateur Sage (réglage User / Password) est refusé.",
            "Vérifiez l'utilisateur et son mot de passe dans Sage (Fichier > Autorisations d'accès). Créez de préférence un utilisateur dédié, par exemple API_WEB, avec les droits sur la Gestion commerciale."),
        new("OM-FICHIER", "Sage : Objets métiers", "introuvable",
            "Le fichier comptable (.mae) ou commercial (.gcm) n'est pas accessible depuis ce poste.",
            "Vérifiez les chemins dans « Mise en service » (bouton Parcourir) et que le compte qui exécute le connecteur a accès au partage où sont les fichiers."),
        new("OM-COM", "Sage : Objets métiers", "classe non inscrite",
            "Les Objets métiers Sage 100c ne sont pas installés sur ce poste.",
            "Installez « Sage 100c Objets métiers » (même version que Sage) depuis le support d'installation Sage."),
        new("OM-AUTRE", "Sage : Objets métiers", null,
            "L'ouverture de la société par les Objets métiers (écriture des commandes) a échoué.",
            "Vérifiez que Sage 100c s'ouvre sur ce poste avec le même compte Windows, les chemins .mae/.gcm et l'utilisateur Sage. Le plus sûr est d'installer le connecteur sur le serveur Sage."),

        // ---- Sage : création des éléments manquants
        new("OM-LICENCE", "Sage : création", "licence",
            "La licence Sage de cette société n'autorise pas l'écriture par les Objets métiers.",
            "Créez l'élément directement dans Sage, ou faites activer une licence Sage qui autorise les Objets métiers en écriture (licence de développement NFR pour un éditeur)."),
        new("OM-LICENCE", "Sage : création", "droit",
            "L'utilisateur Sage n'a pas le droit de créer cet élément.",
            "Donnez à l'utilisateur Sage le droit de création sur les clients et les articles (Fichier > Autorisations d'accès), ou créez l'élément dans Sage."),
        new("OM-CREATION", "Sage : création", null,
            "Sage a refusé la création de l'élément.",
            "Lisez le message de Sage : une famille d'articles, un compte collectif ou une zone obligatoire peut manquer. Vous pouvez aussi créer l'élément directement dans Sage."),

        // ---- Sage : lecture SQL
        new("SQL-BASE", "Sage : lecture SQL", "non valide",
            "La connexion SQL aboutit, mais pas sur la base de la société : les tables Sage (F_ARTICLE, P_REGLEMENT...) sont introuvables. Le nom de la base est vide ou erroné.",
            "Dans « Mise en service », renseignez le champ Base avec le nom de la base SQL de la société (en général le nom du fichier, par exemple BIJOU), puis Enregistrer et tester."),
        new("SQL-BASE", "Sage : lecture SQL", "Invalid object name",
            "La connexion SQL aboutit, mais pas sur la base de la société : les tables Sage sont introuvables.",
            "Renseignez le champ Base avec le nom de la base SQL de la société (par exemple BIJOU)."),
        new("SQL-BASE", "Sage : données nécessaires", "non valide",
            "Les tables Sage sont introuvables : la connexion SQL ne pointe pas sur la base de la société.",
            "Renseignez le champ Base avec le nom de la base SQL de la société (par exemple BIJOU)."),
        new("SQL-AUTRE", "Sage : données nécessaires", null,
            "Le contrôle des données Sage nécessaires n'a pas pu être fait.",
            "Corrigez d'abord la ligne « Sage : lecture SQL », puis relancez le test."),
        new("SQL-LOGIN", "Sage : lecture SQL", "Login failed",
            "Le serveur SQL refuse l'identifiant de connexion.",
            "Vérifiez l'utilisateur et le mot de passe SQL, ou choisissez « Authentification Windows » si le compte qui exécute le connecteur a accès à la base."),
        new("SQL-RESEAU", "Sage : lecture SQL", "error: 40", SqlUnreachableCause, SqlUnreachableFix),
        new("SQL-RESEAU", "Sage : lecture SQL", "introuvable", SqlUnreachableCause, SqlUnreachableFix),
        new("SQL-RESEAU", "Sage : données nécessaires", "error: 40", SqlUnreachableCause, SqlUnreachableFix),
        new("SQL-RESEAU", "Sage : lecture SQL", "network",
            "Le serveur SQL n'est pas joignable (nom, instance, pare-feu).",
            "Vérifiez le nom du serveur et de l'instance (par exemple SERVEUR\\SAGE100), que le service « SQL Server Browser » tourne pour une instance nommée et que le port 1433 est ouvert sur le serveur."),
        new("SQL-CERT", "Sage : lecture SQL", "certifica",
            "Le chiffrement de la connexion échoue : le certificat du serveur SQL n'est pas reconnu.",
            "Ajoutez « TrustServerCertificate=True » à la chaîne de connexion (« Mise en service » le fait automatiquement) ou installez un certificat reconnu sur le serveur SQL."),
        new("SQL-AUTRE", "Sage : lecture SQL", null,
            "La base Sage n'a pas pu être lue.",
            "Vérifiez le serveur, la base (nom de la société) et l'identifiant dans « Mise en service ». Le compte a besoin au minimum du rôle db_datareader."),

        // ---- Sage : prérequis
        new("SAGE-ARTICLES", "Sage : articles à publier", null,
            "Aucun article ne répond aux critères de publication.",
            "Dans Sage, cochez « Publié sur le site marchand » sur les fiches articles à vendre en ligne, ou désactivez le filtre PublieOnly."),
        new("SAGE-DEPOT", "Sage : dépôts de stock", null,
            "Un dépôt indiqué dans la configuration n'existe pas dans Sage.",
            "Corrigez la liste des dépôts (numéros DE_No) ou laissez-la vide pour cumuler tous les dépôts."),
        new("SAGE-CLIENT-WEB", "Sage : client des commandes web", null,
            "Le client générique qui reçoit les commandes web (ou les commandes sans compte) est absent ou en sommeil.",
            "Cliquez sur « Créer les éléments manquants » dans « Mise en service » (création par les Objets métiers), ou créez dans Sage une fiche client (par exemple WEB, « Clients internet ») ou réactivez-la, puis indiquez son numéro dans « Mise en service »."),
        new("SAGE-COLLECTIF", "Sage : compte collectif des nouveaux clients", null,
            "Le compte général utilisé pour créer les nouveaux clients n'existe pas.",
            "Indiquez un compte collectif existant (en général 411000) dans le réglage Orders.CompteCollectif."),
        new("SAGE-SOUCHE", "Sage : souche des pièces web", null,
            "La souche de numérotation indiquée n'existe pas.",
            "Créez la souche dans Sage (Paramètres société > Gestion commerciale > Souches) ou videz le champ « Souche des pièces web » pour utiliser la souche par défaut."),
        new("SAGE-PORT", "Sage : article des frais de port", null,
            "L'article utilisé pour les frais de port est absent : une commande avec port serait rejetée.",
            "Cliquez sur « Créer les éléments manquants » dans « Mise en service », ou créez dans Sage un article non suivi en stock (par exemple PORT, « Frais de port ») avec le bon taux de TVA, puis indiquez sa référence dans « Mise en service »."),
        new("SAGE-FRAIS", "Sage : article des frais additionnels", null,
            "Aucun article n'est prévu pour les frais additionnels (frais de paiement, emballage cadeau...).",
            "Indiquez une référence (par exemple FRAIS) dans « Mise en service » puis cliquez sur « Créer les éléments manquants », ou ignorez l'avertissement si la boutique n'en facture jamais."),
        new("SAGE-NOWEB", "Sage : zone « N° de commande web »", null,
            "La colonne DO_NoWeb n'existe pas dans cette version de Sage.",
            "Mettez Sage à jour ou passez Orders.IdempotenceField à DO_Ref : le numéro de commande web sera alors stocké dans la référence de la pièce."),
        new("SAGE-REGLEMENT", "Sage : modes de règlement", null,
            "Aucun mode de règlement n'est paramétré dans Sage.",
            "Créez les modes de règlement dans Sage (Paramètres société > Tiers > Modes de règlement)."),

        // ---- Boutique
        new("SHOP-CONFIG", "Boutique : API", "JsonException",
            "Un réglage de la boutique a un format invalide dans Config.json.",
            "Rouvrez « Mise en service », vérifiez la connexion à la boutique et cliquez sur Enregistrer : les réglages sont réécrits au bon format."),
        new("SHOP-HTTP", "Boutique : API", "401",
            "La boutique refuse la clé d'API.",
            "WooCommerce : recréez une clé dans Réglages > Avancé > API REST, droits Lecture/Écriture, et recopiez la clé et le secret. Shopify : vérifiez le jeton de l'application."),
        new("SHOP-RESEAU", "Boutique : API", null,
            "La boutique n'est pas joignable depuis ce poste.",
            "Ouvrez l'adresse de la boutique dans un navigateur sur ce poste. Si elle ne s'ouvre pas : vérifiez l'adresse (https://...), le proxy ou le pare-feu, et que le site n'est pas en maintenance."),
        new("WOO-LECTURE", "Boutique : clé d'API (lecture)", null,
            "La clé WooCommerce ne permet pas de lire la boutique.",
            "Recréez une clé dans WooCommerce > Réglages > Avancé > API REST. Sur un site en http (test), la case QueryStringAuth est activée automatiquement par « Mise en service »."),
        new("WOO-ECRITURE", "Boutique : clé d'API (écriture)", null,
            "La clé WooCommerce est en lecture seule : stocks, prix et statuts ne pourront pas être mis à jour.",
            "Modifiez la clé dans WooCommerce > Réglages > Avancé > API REST et choisissez les droits « Lecture/Écriture »."),
        new("WOO-STATUT", "Boutique : statut de commande", null,
            "Un statut de commande à importer n'existe pas dans la boutique.",
            "Utilisez les identifiants WooCommerce des statuts (processing, on-hold, completed...) dans le réglage ImportStatuses."),
        new("SHOP-PAIEMENT", "Boutique : moyens de paiement", null,
            "Aucun moyen de paiement n'est activé dans la boutique : les règlements ne pourront pas être reliés.",
            "Activez au moins un moyen de paiement dans WooCommerce > Réglages > Paiements, puis reliez-le à un mode de règlement Sage dans « Liaisons »."),
        new("SHOPIFY-DROITS", "Boutique : droits de l'application", null,
            "L'application Shopify n'a pas tous les droits nécessaires aux flux activés.",
            "Dans Shopify, ajoutez les autorisations indiquées à l'application personnalisée, réinstallez-la et recopiez le nouveau jeton."),
        new("SHOPIFY-STOCK", "Boutique : emplacement de stock", null,
            "L'emplacement de stock Shopify n'est pas déterminé.",
            "Indiquez l'identifiant de l'emplacement (LocationId) quand la boutique en a plusieurs."),

        // ---- Divers
        new("REGL-LIAISONS", "Règlements : correspondances", null,
            "Un moyen de paiement de la boutique n'est relié à aucun mode de règlement Sage.",
            "Dans l'onglet « Liaisons Sage / boutique », reliez chaque moyen de paiement à un mode de règlement Sage."),
        new("FILE-REESSAI", "File de réessai", null,
            "Des éléments attendent une correction.",
            "Ouvrez « Suivi des flux » : chaque élément indique sa cause. Corrigez-la puis cliquez sur « Réessayer au prochain passage »."),
        new("EXEC", "Exécution du diagnostic", null,
            "Le programme du connecteur n'a pas pu être lancé ou a échoué.",
            "Vérifiez que SageConnector.exe est présent dans le dossier d'installation et que la configuration est valide (« Mise en service » > Enregistrer)."),
    };

    private const string SqlUnreachableCause = "Le serveur SQL n'est pas joignable : service SQL Server arrêté, ou nom de serveur ou d'instance incorrect.";
    private const string SqlUnreachableFix = "Sur le serveur Sage, ouvrez « Services » et démarrez « SQL Server (…) » s'il est arrêté. Vérifiez sinon le champ Serveur dans « Mise en service » (par exemple SERVEUR\\SAGE100 pour une instance nommée, avec le service « SQL Server Browser » démarré) et le pare-feu.";

    /// <summary>Aide pour un contrôle en erreur ou en avertissement, ou null (contrôle réussi ou inconnu).</summary>
    public static DiagnosticHint? For(DiagnosticResult result)
    {
        if (result.Status == DiagnosticStatus.Ok) return null;
        foreach (var rule in Rules)
        {
            if (!result.Check.StartsWith(rule.Check, StringComparison.OrdinalIgnoreCase)) continue;
            if (rule.Contains is not null && result.Detail.IndexOf(rule.Contains, StringComparison.OrdinalIgnoreCase) < 0) continue;
            return new DiagnosticHint(rule.Code, rule.Cause, rule.Fix);
        }
        return null;
    }

    /// <summary>Toutes les aides (catalogue des erreurs), dans l'ordre.</summary>
    public static IEnumerable<(string Code, string Check, string Cause, string Fix)> Catalogue() =>
        Rules.Select(r => (r.Code, r.Check, r.Cause, r.Fix));
}
