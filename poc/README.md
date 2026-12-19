# Environnement de PoC (WooCommerce + PrestaShop en local)

Deux boutiques de test en Docker, sans aucun lien avec un client. Sage 100c reste à installer à part
(société de test, Objets métiers, SQL) : il n'existe pas d'image Docker Sage.

> **Non testé ici** : ces fichiers n'ont pas pu être exécutés dans l'environnement où ils ont été écrits
> (pas de Docker). La syntaxe du `docker-compose.yml` est valide ; le premier `up` peut demander un ajustement
> (version d'image, attente de la base).

## 1. Démarrer

```
cd poc
copy .env.example .env      (facultatif : changer les mots de passe de test)
docker compose up -d
docker compose logs -f woo-setup     # attendre « WooCommerce prêt »
```

L'installation de PrestaShop prend quelques minutes au premier démarrage (`docker compose logs -f prestashop`).

| Boutique | Site | Administration | Compte |
|---|---|---|---|
| WooCommerce | http://localhost:8080 | /wp-admin | admin / mot de passe de `.env` |
| PrestaShop | http://localhost:8081 | /admin-poc | admin@example.test / mot de passe de `.env` |

## 2. WooCommerce : clés REST

1. WooCommerce > Réglages > Avancé > API REST > Ajouter une clé, permission **Lecture/Écriture**.
2. Poser `WOO_KEY_POC` et `WOO_SECRET_POC` (variables d'environnement Windows).
3. Créer quelques produits et une commande de test passée au statut « En cours » (`processing`).

## 3. PrestaShop : Webservice

1. Paramètres avancés > Webservice : activer le Webservice, puis **Ajouter une clé**.
2. Droits (cocher GET, POST, PUT, et DELETE si besoin de nettoyer) sur : `products`, `stock_availables`,
   `customers`, `addresses`, `orders`, `order_details`, `order_histories`, `order_states`, `carts`,
   `combinations`, `categories`, `countries`, `languages`, `currencies`, `tax_rules`, `taxes`.
   (Liste de départ : une erreur 401 ou 403 sur une ressource dit laquelle il manque.)
3. Poser `PRESTA_KEY_POC`.

## 4. PrestaShop : état « Importée dans Sage »

Commandes > Statuts > Ajouter un statut : nom « Importée dans Sage », **sans envoi d'e-mail**, non facturé,
non logable. Reporter son identifiant (visible dans l'adresse de modification) dans `StateAfterImport`.
`ImportStateIds` = `[2]` (« Paiement accepté » en installation standard).

## 5. Lancer le connecteur

1. Copier `Config.poc.example.json` en `Config.json` à côté de `SageConnector.exe`, adapter les chemins Sage.
2. Dans la société Sage de test : articles avec `AR_Publie`, une référence `PORT`, une `REMISE` si besoin,
   le client « WEB ».
3. Toujours commencer par une simulation :
   `SageConnector.exe --dry-run` puis sans l'option.
4. Licence de test : `Connector.LicenseTool keygen`, puis `issue` avec les sociétés `POC_WOO` et `POC_PRESTA`
   (voir README principal, section Licence).

## 6. Scénarios à rejouer (checklist du PoC)

| # | Scénario | Résultat attendu |
|---|---|---|
| 1 | Commande simple, articles connus | document de vente créé dans Sage, commande marquée importée |
| 2 | Même commande relancée | aucun doublon |
| 3 | Commande avec remise | ligne de remise, total TTC égal à celui de la boutique |
| 4 | Article inconnu de Sage | rejet motivé dans le journal, rien créé |
| 5 | Arrêt du processus en cours de route, relance | reprise sans doublon |
| 6 | Modification de prix et de stock dans Sage | boutique à jour après le passage suivant |
| 7 | Licence échue | arrêt des flux avec message, rien de perdu |
| 8 | `--dry-run` | aucune écriture, ni Sage ni boutique |

## 7. Tout effacer

`docker compose down -v` supprime les conteneurs **et** les données des boutiques de test.
