# SageConnector : connecteur référentiel (Sage 100c) / boutiques (WooCommerce, Shopify, PrestaShop, ...)

Trois flux, pilotés par `Config.json`, une base SQLite par société pour l'idempotence et le journal.
Le référentiel (Sage) et chaque boutique sont des **plugins** : un projet chacun, assemblés par la configuration.

| Flux | Sens | Ce qu'il fait |
|---|---|---|
| `clients` | référentiel → boutique | Publie les clients ayant un e-mail valide (désactivé par défaut, voir plus bas) |
| `articles` | référentiel → boutique | Crée/met à jour les produits simples : nom, prix, stock, poids. Ne republie que ce qui a changé |
| `commandes` | boutique → référentiel | Crée un document de vente par commande, retrouve le client, marque la commande dans la boutique |

Sage reste le référentiel : articles, stocks et clients ne remontent jamais de la boutique vers Sage. Seules les commandes vont de la boutique vers Sage. En mode `ParAcheteur`, un acheteur inconnu de Sage fait rejeter la commande ; la création de client depuis une commande n'existe que si `Orders.CreateCustomerIfMissing` est activé explicitement (désactivé par défaut).

## Architecture

```
 Plugins boutique                      Cœur                              Plugin référentiel
 Connectors.WooCommerce  ┐                                          ┌  Sage.Referential
 Connectors.Shopify      ┼──▶  Connector.Core  ◀──  Connector.Engine ◀┤   (Sage.Sql, Sage.ObjetsMetiers,
 Connectors.PrestaShop   ┘   modèle canonique        flux, idempotence  └    Sage.Mapping, Sage.Models)
                             + ports + fabriques          ▲
                                                   Connector.Host (console, registre des plugins)
```

Le cœur ne connaît ni Sage ni aucune boutique : il définit un **modèle canonique** volontairement pauvre (`Product`, `Customer`, `Order`) et des **ports** :

| Côté | Port | Rôle |
|---|---|---|
| Référentiel | `IProductSource`, `ICustomerSource` | lire articles et clients |
| Référentiel | `IOrderSink`, `IReferentialLookup` | écrire une commande ; retrouver une pièce par référence, un client par e-mail, lire un total |
| Boutique | `IProductPublisher`, `ICustomerPublisher` | publier articles et clients |
| Boutique | `IOrderSource` | lire les commandes à importer, les marquer comme importées |

Un plugin se présente par une **fabrique** (`IReferentialFactory` ou `IChannelFactory`) qui reçoit sa section `Settings` de la configuration et renvoie un adaptateur. Un port non pris en charge reste `null` ; l'hôte refuse alors proprement le flux correspondant (message clair, pas de plantage).

| Projet | Rôle | Dépendances externes |
|---|---|---|
| `Connector.Core` | Modèle canonique, ports, fabriques, configuration générique | aucune |
| `Connector.Engine` | Les trois flux (idempotence, reprise, journal) | aucune |
| `Connector.Store.Sqlite` | Correspondances référentiel ↔ boutique + journal | Microsoft.Data.Sqlite |
| `Connectors.WooCommerce` | Plugin WooCommerce (REST v3) | aucune |
| `Connectors.Shopify` | Plugin Shopify (Admin GraphQL) | aucune |
| `Connectors.PrestaShop` | Plugin PrestaShop (Webservice XML) | aucune |
| `Sage.Referential` | Plugin Sage 100c : assemble lecture SQL et écriture Objets métiers | — |
| `Sage.Sql` | Lecture SQL : articles, stock, clients, recherches | Dapper, SqlClient |
| `Sage.ObjetsMetiers` | **Écriture** des commandes via les Objets métiers (thread STA unique) | `Objets100cLib.dll` |
| `Sage.Mapping`, `Sage.Models` | POCO fidèles aux tables, conversion vers le canonique, `SageConfig` | aucune |
| `Connector.Licensing` | Licence signée (ECDSA P-256), contrôle de période et de couverture, renouvellement en ligne | aucune |
| `Connector.LicenseTool` | **Outil de l'émetteur** (clé privée) : génère les clés, émet et inspecte les licences. Ne jamais livrer aux clients | aucune |
| `Connector.Host` | Exécutable `SageConnector.exe`, registre des plugins, contrôle de licence, `--diagnostic` | tout ce qui précède |
| `Connector.BackOffice` | Logique de l'interface d'administration : édition de `Config.json`, suivi des flux, lancement de l'exécutable | aucune |
| `SageConnector.Wpf` | Interface d'administration (`SageConnectorAdmin.exe`) : liaisons, diagnostic, suivi des flux | — |
| `tests/Connector.SmokeTests` | Tests sans dépendance (faux Woo, Shopify, PrestaShop, faux Sage) | aucune |

### Ajouter une boutique (Odoo, ShippingBo...)

1. Créer `Connectors.MaBoutique` (référence : `Connector.Core` seulement).
2. Une classe de réglages (ses clés d'API, URL...) ; une classe par port utile (`IProductPublisher`, `ICustomerPublisher`, `IOrderSource`) ; une fabrique `IChannelFactory` dont `Type` est l'identifiant de configuration (`"odoo"`).
3. Référencer le projet dans `Connector.Host.csproj` et ajouter **une ligne** dans `PluginRegistry.cs`.
4. Dans `Config.json` : `"Shop": { "Type": "odoo", "Settings": { ... } }`.

Les flux, l'idempotence et le journal ne changent pas. Une plateforme qui ne fait que des commandes (ShippingBo) ne fournit que `IOrderSource`.

### Ajouter un autre logiciel de référence

Même principe avec `IReferentialFactory` (`Referential.Type`) : fournir les ports qu'il sait servir (`IProductSource`, `ICustomerSource`, `IOrderSink`, `IReferentialLookup`). Le modèle canonique ne contient rien de propre à Sage : la richesse de Sage (gammes, dépôts, conditionnements) reste dans `Sage.*`.

## Mise en route

1. Déposer `Objets100cLib.dll` (assembly d'interopérabilité des Objets métiers, installée avec Sage) dans `libs\sage\`, ou compiler avec `-p:SageObjetsMetiersDir="C:\chemin\"`.
2. Aligner la bitness : `PlatformTarget` est à `x86` dans `Sage.ObjetsMetiers`, `Sage.Referential` et `Connector.Host`. Mettre `x64` si vos Objets métiers sont en 64 bits.
3. Copier `Config.example.json` en `Config.json`, à côté de `SageConnector.exe`. Les secrets se donnent par variable d'environnement : `"env:NOM_VARIABLE"`. Une société = un couple `Referential` + `Shop` ; plusieurs sociétés (ou plusieurs boutiques sur le même Sage) se déclarent côte à côte, avec un `DocumentRefPrefix` différent par boutique.
4. Côté boutique, voir ci-dessous.
5. Dans Sage : créer le client web (mode `Unique`) et l'article de port (`ShippingArticleRef`). Cocher « publié sur le site marchand » sur les articles à publier si `PublieOnly` est actif.
6. **Toujours commencer par une simulation** :

```
SageConnector --dry-run                     # lit Sage et la boutique, n'écrit nulle part
SageConnector --flow articles               # un seul flux
SageConnector --company MA_SOCIETE --flow commandes
SageConnector --force --flow articles       # republie tout, même inchangé
```

Codes de sortie : `0` tout va bien, `1` au moins une erreur dans un flux, `2` configuration ou arguments invalides, `3` licence absente, invalide ou échue (aucun flux exécuté). Planification : tâche planifiée Windows toutes les 5 à 15 minutes. Un verrou par société empêche deux exécutions simultanées.

### WooCommerce (`"Type": "woocommerce"`)

Créer une clé d'API REST (lecture/écriture) ; le site doit être en HTTPS. Les commandes importées reçoivent la méta `_sage_document` et une note ; `StatusAfterImport` permet en plus de changer leur statut.

### Shopify (`"Type": "shopify"`)

- **API** : Admin GraphQL uniquement (REST est abandonné par Shopify pour les nouvelles applications). La version est figée dans `ApiVersion` (`2026-10`) : Shopify en publie une par trimestre et retire les plus anciennes ; la changer est une décision à tester.
- **Authentification, une des deux** : `AccessToken` (jeton d'une application « legacy » existante), ou `ClientId` + `ClientSecret` d'une application du Dev Dashboard. Dans ce second cas le jeton dure 24 h et est renouvelé automatiquement, **mais uniquement pour une boutique de la même organisation que l'application** ; pour la boutique d'un client, il faut passer par l'installation de l'application et son jeton.
- **Droits à accorder** : `read_products`, `write_products`, `read_inventory`, `write_inventory`, `read_orders`, `write_orders`, plus `read_customers`, `write_customers` si le flux `clients` est activé.
- **Données clients des commandes** : e-mail, nom et adresses ne sont renvoyés que si l'application est approuvée pour les « protected customer data » (Dev Dashboard). Sans cela, le connecteur s'arrête avec un message explicite.
- **Fenêtre de 60 jours** : sans l'accès `read_all_orders`, seules les commandes des 60 derniers jours sont visibles. Une commande restée plus longtemps en attente n'est plus importée.
- **Emplacement de stock** : `LocationId` est obligatoire dès qu'il y a plusieurs emplacements actifs ; avec un seul, il est détecté.
- **Stock** : écrit par `inventorySetQuantities` sans condition sur l'ancienne quantité (`changeFromQuantity: null`, Sage fait foi), avec une clé `@idempotent` : un échec réseau est rejoué sans risque de double application. Les autres mutations ne sont jamais rejouées après une erreur 5xx (elles ont pu être appliquées).
- **Produits** : un produit = une variante, clé = SKU (égalité exacte, doublon de SKU refusé). Un produit dont la création échoue à mi-parcours est supprimé pour ne pas laisser de doublon.
- **Commandes** : filtrées par `ImportQuery` (`financial_status:paid` par défaut) hors étiquette `ImportedTag`. Une fois la pièce créée, la commande reçoit cette étiquette (elle sort des passages suivants), le numéro de pièce dans le métachamp `sage.document`, et `MismatchTag` en cas d'écart de total. Les commandes annulées sont ignorées. Prix et port sont ramenés en HT (Shopify peut être en TTC : `taxesIncluded`). Une commande modifiée ou remboursée avant import n'est pas reprise fidèlement : l'écart de total le signale.
- **Clients** (`Customers.Enabled`) : `customerSet` par e-mail ; il n'envoie pas d'invitation de compte. Le numéro Sage est stocké dans le métachamp `sage.ct_num`.
- **SKU** : le SKU Shopify doit être la référence article Sage ; une ligne sans SKU (article libre, pourboire) rejette la commande.

### PrestaShop (`"Type": "prestashop"`)

- **Webservice** : activer le Webservice (Paramètres avancés > Webservice), créer une clé avec les droits lecture/écriture sur `products`, `stock_availables`, `customers`, `addresses`, `countries`, `currencies`, `orders`, `order_histories` (lecture seule sur `orders`, `countries`, `currencies`). HTTPS obligatoire, sauf pour une boutique de test sur `localhost` (voir `poc/`). Tout est échangé en XML : le JSON du Webservice est instable sur certaines versions.
- **État « importée »** (`StateAfterImport`, obligatoire) : PrestaShop n'a pas d'étiquette de commande. Le connecteur importe les commandes des états `ImportStateIds` (2 = « Paiement accepté ») puis les passe dans votre état dédié via `order_histories` ; c'est ce qui les sort des passages suivants. **Créez cet état sans envoi d'e-mail** (Paramètres de la boutique > Commandes > Statuts), sinon chaque client reçoit un message. Il ne doit pas figurer dans `ImportStateIds`.
- **Numéro de commande** : l'identifiant (`id_order`), pas la « référence » affichée : plusieurs commandes d'un même panier (transporteurs multiples) partagent la même référence. `DO_Ref` = préfixe + id.
- **Prix** : PrestaShop enregistre ses prix **HT** ; un article Sage en prix TTC est refusé, et `Articles.ShopPricesIncludeTax` doit rester `false`. Renseigner `TaxRulesGroupId` sinon les produits créés s'affichent sans TVA.
- **Produits** : clé = référence (égalité exacte, doublon refusé), un produit simple, brouillon (`active = 0`) par défaut, catégorie `DefaultCategoryId`. Le Webservice remplace la ressource à chaque PUT : le connecteur relit le produit, ne modifie que les champs de `SyncFields` et renvoie le tout sans les champs en lecture seule ni les associations. Stock : ligne `stock_availables` du produit (hors déclinaisons), `depends_on_stock = 0`.
- **Clients** : e-mail comme clé, adresses « Sage » (facturation) et « Sage-livraison » créées ou mises à jour, pays résolu par code ISO (un pays désactivé dans PrestaShop rejette le client). Le Webservice n'envoie pas d'e-mail de bienvenue ; mot de passe aléatoire, le client utilise « mot de passe oublié ». Prénom et nom sont nettoyés des caractères refusés par PrestaShop (chiffres, `@`, `()`...). Le numéro Sage est dans la note privée du client.
- **Commandes** : lignes en HT (`unit_price_tax_excl`). PrestaShop ne donne les remises de la commande (règles panier, codes promo, port offert) qu'en un total HT : le connecteur les **répartit au prorata du HT de chaque ligne et du port** (arrondi au centime, reste sur la plus grosse ligne) et les écrit en **remise de ligne** dans Sage. Chaque part prend ainsi le taux de TVA de sa ligne, comme l'exige la TVA sur une commande à plusieurs taux ; une ligne de remise unique à un seul taux fausserait la TVA collectée. Le prix d'origine reste visible ; si votre version de Sage interprète la remise en montant autrement que prévu (contrôle du montant HT de la ligne après écriture), la ligne passe en prix net, montant et TVA restant justes. L'emballage cadeau reste une ligne positive sur `FeeArticleRef`. Le total TTC de PrestaShop est comparé à celui de Sage. Une carte cadeau « polyvalente » est un moyen de paiement, pas une remise : à ne pas créer comme règle panier.
- **Filtres** : une référence ou un e-mail contenant `| , [ ] % & \` est refusé (ces caractères changent le sens d'un filtre PrestaShop).
- **Multiboutique** : `ShopId` (`id_shop`). Non testé.

## Interface d'administration

`SageConnectorAdmin.exe` (projet `SageConnector.Wpf`, Windows) se place dans le même dossier que `SageConnector.exe` et `Config.json` (chemins réglables dans `BackOffice.json`). Trois écrans, pour la société choisie en haut :

- **Liaisons Sage / boutique** : réglages de connexion Sage (chaîne SQL, chemins `.mae`/`.gcm`, utilisateur API_WEB), de la boutique, des commandes (client web, article de port, B2B, idempotence, réessai...) et correspondance des moyens de paiement boutique → modes de règlement Sage. « Enregistrer » valide la configuration complète avec les mêmes règles que l'exécutable, refuse tout ce qui est invalide (le fichier n'est pas touché) et garde l'ancien fichier en `.bak`. Les secrets sont masqués ; sur les environnements de test ils sont stockés en clair dans `Config.json` (ou `env:NOM`). Les commentaires du fichier ne sont pas conservés à l'enregistrement.
- **Diagnostic** : lance `SageConnector.exe --diagnostic` (lecture SQL de Sage, ouverture de la connexion Objets métiers sans rien écrire, API de la boutique, correspondances de paiement, file de réessai) et affiche pour chaque contrôle ce qui marche ou ce qu'il faut corriger. Le même contrôle existe en ligne de commande : `SageConnector.exe --diagnostic --company NOM`.
- **Suivi des flux** : dernière activité et erreurs sur 24 h par flux, commandes à corriger (raison, nombre d'essais, prochain essai, « action requise »), journal filtrable, et boutons « Simuler un passage » / « Lancer maintenant » (ils lancent l'exécutable : même verrou par société que la tâche planifiée, donc jamais deux passages simultanés).

## Particuliers / professionnels, règlements et factures

**Typologie.** Un acheteur est *professionnel* (B2B) s'il porte un **SIRET valide** (14 chiffres, espaces tolérés ; pas de clé de Luhn : des établissements, comme certains de La Poste, ne la respectent pas). Sinon c'est un particulier (B2C). Source du SIRET : PrestaShop = champ `siret` de la fiche client ; WooCommerce = méta de la commande (`SiretMetaKey`, défaut `_billing_siret`, selon votre plugin de champs) ; Shopify = métachamp client (`SiretMetafield`, ex. `custom.siret`). Côté Sage, `Customers.Kind` (`All`, `B2B`, `B2C`) filtre les clients publiés vers la boutique, et le SIRET est écrit dans la boutique.

**Commandes (`Orders.B2B`).** Une commande B2B est rattachée au client Sage ayant ce SIRET ; **jamais créé**, la commande est rejetée (motif au journal) si le SIRET est introuvable ou porté par plusieurs clients. `DocumentType` peut différer pour le B2B (ex. `Facture`). `ImportUnpaid` : une commande B2B non payée (virement, paiement à échéance) est importée **sans règlement** ; il faut déclarer son statut côté boutique (`UnpaidImportStatuses` Woo, `UnpaidImportStateIds` PrestaShop, `UnpaidImportQuery` Shopify). Une commande de particulier non payée n'est **jamais** importée.

**Modes de règlement (`Orders.Payments`).** Le moyen de paiement de la boutique (Woo `payment_method`, PrestaShop `module`, passerelle Shopify) est converti en mode de règlement Sage par `Mappings` (`Shop` = identifiant technique ou libellé, `SageMode` = libellé Sage), à défaut `DefaultSageMode`, sinon la commande est rejetée : jamais de mode deviné. Un règlement du montant payé est enregistré avec le document (`RecordPayment`). Si le règlement échoue, le document reste créé et la commande est marquée avec un avertissement. **`SageConnector --payments`** liste les modes Sage, les moyens de la boutique et ce qui n'est pas relié.

**Suivi des règlements B2B (flux `reglements`).** Pour les commandes B2B importées non payées : quand toutes les factures Sage de la commande sont soldées, la commande est marquée payée dans la boutique (Woo `PaidStatus`, PrestaShop `PaidStateId`, Shopify `orderMarkAsPaid`). PrestaShop : `PaidStateId` ne doit être ni dans `ImportStateIds`/`UnpaidImportStateIds` ni égal à `StateAfterImport` (relecture en boucle ; la configuration le refuse).

**Factures (flux `factures`, `Invoices.Enabled`).** Pour chaque commande importée, le connecteur cherche la facture émise dans Sage (même `DO_Ref`, types `InvoiceDocumentTypes`), récupère le PDF et l'envoie **par e-mail en pièce jointe à l'adresse du client dans Sage**, une seule fois (`Invoices.Mail`, identifiants en `env:`). Origine du PDF, `Referential.Settings.InvoiceFile.Mode` :
- `Sql` : requête de votre choix (paramètre `@invoice`) renvoyant `Content` (varbinary, par exemple une colonne FILESTREAM) et éventuellement `FileName`. Le nom de la table n'est volontairement pas supposé ;
- `Folder` : dossier où Sage ou votre GED dépose les PDF (`FileNamePattern`, ex. `{invoice}.pdf`).

**À valider sur votre Sage 100c v12** (non exécuté) : table des modes de règlement (`PaymentModesQuery`, défaut `P_REGLEMENT`/`R_Intitule`), échéances `F_DOCREGL.DR_Regle` pour le solde, `F_COMPTET.CT_Siret`, types de pièce facture (6/7), et surtout **l'enregistrement du règlement par les Objets métiers** (`RecordPayment` dans `SageObjetsMetiersWriter.cs`, en liaison tardive : un nom de membre erroné donne « règlement non enregistré (...) » au journal, sans bloquer la commande).

## Licence (abonnement mensuel)

Le connecteur ne s'exécute qu'avec un fichier `License.lic` (à côté de `Config.json`, chemin réglable dans `License.Path`). Le contrôle a lieu avant tout accès à Sage ou à une boutique.

**Ce que contient une licence** : un contrat (`LicenseId`), le client, les sociétés couvertes (noms de `Config.json`, `*` = toutes), les types de boutique couverts (`woocommerce`, `shopify`, `prestashop`, `*`), la fin de la période payée, et des jours de tolérance. Elle est signée avec une clé privée que **vous seul** détenez ; le connecteur ne contient que la clé publique : modifier le fichier (date, société) invalide la signature.

**États** : *valide* (période payée) ; *tolérance* (période échue, le connecteur continue et avertit en console et dans le journal de chaque société) ; *échue* ou *invalide* (aucun flux, code de sortie 3). Une société ou une boutique non couverte est ignorée (code 3) sans bloquer les autres. `SageConnector --license-info` affiche l'état.

**Contrôle mensuel du paiement** : à moins de `License.RenewWindowDays` (10) jours de l'échéance, et après, le connecteur appelle `License.RenewUrl` (POST `{licenseId, customer, validUntil}`). Le serveur répond `200` + nouveau fichier de licence si le client est à jour, `402`/`403` s'il ne l'est pas (le corps est le motif), toute autre réponse = injoignable. En cas de refus ou de réseau coupé, la licence actuelle continue jusqu'à la fin de sa tolérance. La décision « payé ou non » appartient au serveur, qui ne fait que signer. Sans `RenewUrl`, le renouvellement se fait en déposant un nouveau fichier `.lic`.

### Mise en place (émetteur)

1. `LicenseTool keygen --private private.pem --public public.pem` : conserver `private.pem` hors ligne (coffre, sauvegarde). Perdue, plus aucune licence ne peut être émise ; copiée chez un client, il peut s'en émettre.
2. Remplacer le contenu de `src/Connector.Host/license-public.pem` par la clé publique, recompiler et distribuer. Tant que ce fichier est le texte d'origine, le connecteur refuse de démarrer (« clé publique non initialisée »).
3. Chaque mois (ou par période choisie) : `LicenseTool issue --key private.pem --id CLIENT-001 --customer "Société X" --companies SOC1,SOC2 --plugins shopify --months 1 --grace 15 --out CLIENT-001.lic`, puis déposer le fichier chez le client.
4. Pour automatiser : un petit serveur HTTP qui reçoit la demande de renouvellement, consulte l'état de paiement du client dans le système de facturation de l'entreprise, et renvoie une licence signée (ou 402). Il n'est pas fourni : il dépend du système de facturation et de l'hébergement choisis.

### Limites à connaître

- Un exécutable .NET se décompile : un développeur motivé peut retirer le contrôle. La licence dissuade et rend le non-paiement visible ; la protection réelle est le contrat. Une obfuscation peut être ajoutée, elle n'est pas fournie.
- La détection d'horloge reculée est un fichier `License.lic.clock` : un garde-fou contre l'oubli, pas contre la fraude.
- Le connecteur reste installé chez le client (les Objets métiers Sage et la base SQL sont locaux) : ce n'est pas du SaaS au sens strict. Seuls le serveur de licences et, plus tard, un éventuel tableau de bord de supervision peuvent être hébergés.
- Une licence échue arrête les flux sans rien perdre : les commandes restent en attente côté boutique et sont importées au renouvellement (sous réserve de la fenêtre de 60 jours de Shopify).

## Garanties et comportements à connaître

- **Idempotence des commandes** : triple contrôle avant toute écriture, par la table de correspondance, puis par `DO_NoWeb` dans Sage (numéro de commande web = préfixe + numéro, écrit dans la pièce à sa création), puis par `DO_Ref`. `DO_Ref` reste informatif : un utilisateur peut le modifier dans Sage sans provoquer de doublon. `Orders.IdempotenceField = "DO_Ref"` rétablit l'ancien comportement (DO_NoWeb non écrit). Un plantage entre la création du document et l'écriture de la correspondance est rattrapé au passage suivant, sans doublon.
- **File de réessai** : une commande refusée (article inconnu, client introuvable, fiche client en cours d'édition dans Sage...) ou en erreur est enregistrée dans la base SQLite avec sa raison, lisible par le client, puis reprise avec des délais croissants (`Orders.Retry.BackoffMinutes`, 5/15/30/60 min par défaut). Elle n'est jamais abandonnée : après `ActionRequiredAfterAttempts` essais elle est signalée « action requise ». Elle sort de la file dès qu'elle est importée, ou quand la boutique ne la renvoie plus (annulée).
- **Un échec n'en bloque pas un autre** : chaque commande, produit ou client est traité isolément. Après 10 erreurs consécutives (5 pour les commandes), le flux s'arrête : boutique ou Sage probablement indisponible.
- **Rien n'est corrigé en silence** : commande sans SKU, article inconnu, port sans article de port, client sans e-mail valide, e-mail en doublon, prix TTC contre boutique en HT : l'élément est rejeté avec un motif dans le journal.
- **Contrôle des totaux** : après création du document, le total TTC Sage (`DO_TotalTTC`, lu en SQL) est comparé au total boutique. Au-delà de `TotalTolerance`, avertissement dans le journal et marquage de la commande. Le document est conservé.
- **Produits** : créés en brouillon (`NewProductStatus`). Les mises à jour ne touchent que les champs de `SyncFields`.
- **Plusieurs boutiques, un Sage** : les correspondances sont clés par type de boutique ; un `DocumentRefPrefix` distinct par boutique évite toute collision de `DO_Ref`.
- **Journal** : table `Journal` de `data\<société>.db` (conservée 90 jours).

### Attention : flux `clients`

Selon la boutique, la création d'un client par l'API peut envoyer un e-mail d'invitation ou « nouveau compte » (WooCommerce le fait). Le flux est donc désactivé par défaut. Avant de l'activer : limiter le périmètre avec `Customers.SqlFilter`, tester en `--dry-run`, et vérifier les e-mails de la boutique.

## À valider avant la mise en production

**Colonnes et valeurs Sage supposées** (à contrôler sur votre base) : `AR_Publie`, `AR_SuiviStock` (0 = non suivi), `AR_PrixTTC` (0/1), `AR_PoidsNet` (unité : `WeightToKgFactor`), `F_ARTSTOCK` (`AS_QteSto`, `AS_QteRes`, `DE_No`), `F_DOCENTETE` (`DO_Domaine` = 0 pour les ventes, `DO_Ref`, `DO_Piece`, `DO_TotalTTC`), `F_COMPTET` (`CT_Type` = 0 pour les clients, `CT_EMail`, `CT_Pays` en texte).

**DO_NoWeb** : existence et longueur (supposée 17 caractères) de la colonne `F_DOCENTETE.DO_NoWeb`, nom de la propriété sur `IBODocumentVente3` (écriture en accès dynamique : une erreur remonte avec un message explicite et la commande part en file de réessai plutôt que de créer une pièce sans clé d'idempotence). Test de connexion Objets métiers du diagnostic (`ProbeAsync`) : mêmes réserves que l'ouverture de la connexion.

**Objets métiers** (`SageObjetsMetiersWriter.cs`) : ouverture de la connexion, `CreateType`, `SetDefaultClient`, `SetDefaultDO_Piece`, `SetDefaultArticle`, création du client. C'est la partie la plus susceptible de demander des ajustements.

**PrestaShop, comportements du Webservice écrits d'après la documentation sans appel réel** : champs obligatoires à la création d'un produit, d'un client et d'une adresse (le schéma `?schema=blank` de VOTRE version fait foi : une erreur 400 liste les champs manquants), retrait des champs en lecture seule d'un produit (`manufacturer_name`, `quantity`, `position_in_category`), absence de mot de passe lors d'un PUT client, comportement d'un PUT produit sans `associations`, POST sur `order_histories`. À valider sur une boutique de test, sur votre version de PrestaShop (8.x et 9.x ont le même Webservice historique).

**Shopify, formes GraphQL écrites d'après la documentation sans appel réel** : `productCreate` + `productVariantsBulkUpdate` (`inventoryItem { sku tracked measurement }`), `inventorySetQuantities` (`changeFromQuantity`, `@idempotent`), `inventoryActivate`, `customerSet` (identifiant + métachamps), `orderUpdate` (métachamps), `tagsAdd`, et le calcul HT des lignes (`originalTotalSet` − `discountAllocations` − taxes si `taxesIncluded`). À valider sur une boutique de développement avant toute boutique réelle : une erreur de champ est renvoyée par Shopify avec un message précis et remonte telle quelle dans le journal.

## Ce qui est vérifié, et ce qui ne l'est pas

| Élément | État |
|---|---|
| Core, Models, Mapping, Woo, Shopify, PrestaShop, Engine (dont B2B, règlements, factures) | Compilés sans erreur ni avertissement |
| Logique des flux, JSON envoyé à Woo, requêtes GraphQL envoyées à Shopify, XML envoyé à PrestaShop, idempotence, reprise, rejets, limitation de débit, renouvellement de jeton, configuration par plugins, signature et période de licence, renouvellement, horloge | Exécutés : 215 vérifications (hors 5 sur la vraie base SQLite, voir ci-dessous) dans `tests/Connector.SmokeTests` (faux Woo, Shopify, PrestaShop, faux Sage) |
| Contrôle de licence de bout en bout (outil d'émission + hôte avec clé publique intégrée : sans licence, falsifiée, échue, en tolérance) | Exécuté sur une compilation de test |
| Sage.Sql, Sage.Referential, Store.Sqlite, Host, ObjetsMetiers | Compilés **uniquement contre des stubs** de Dapper, SqlClient, Sqlite et Objets100cLib : cohérence interne vérifiée, pas l'exactitude des API réelles |
| `Connector.BackOffice` (édition et validation de configuration, arguments et lecture de sortie de l'exécutable), modèles de vue WPF | Logique exécutée dans les 215 vérifications ; modèles de vue compilés contre des stubs WPF |
| XAML et `App.xaml.cs` de `SageConnector.Wpf` | **Non compilés** (pas de Windows ici) : XAML contrôlé seulement comme XML bien formé. Attendez-vous à corriger de petites erreurs au premier build |
| Test sur la vraie base SQLite (`SqliteRetryTests`, 5 vérifications : file de réessai conservée après réouverture, journal filtré) | Écrit mais **non exécuté** ici (le paquet Microsoft.Data.Sqlite n'est pas installable hors ligne) ; requêtes SQL seulement vérifiées avec le sqlite3 de Python |
| Requêtes SQL Sage, Objets métiers, vrai WooCommerce, vrai Shopify, vrai PrestaShop | **Jamais exécutés** |

## Hors périmètre de cette version

- Adresse de livraison de la commande : non reportée dans Sage (seule l'adresse de facturation crée le client). À ajouter via le lieu de livraison du document ou `F_LIVRAISON`.
- Note du client, mode de règlement, règlement/acompte du paiement.
- Conversion HT/TTC des prix (refusée si Sage et boutique divergent), tarifs par catégorie, prix promotionnels.
- Articles à gamme, conditionnements, nomenclatures ; produits Shopify à plusieurs variantes, déclinaisons PrestaShop. Seuls les articles simples sont lus.
- Annulations, remboursements et retours ; commandes Shopify modifiées avant import.
- Retour du tracking et du statut d'expédition vers la boutique.
- Sélecteur de clients à publier plus fin que `SqlFilter` ; clients multi-contacts ; adresses de livraison multiples.
