# Environnement de PoC (WooCommerce en local)

Une boutique de test en Docker, sans aucun lien avec un client. Sage 100c reste à installer à part
(société de test, Objets métiers, SQL) : il n'existe pas d'image Docker Sage.

## 1. Démarrer

```
cd poc
copy .env.example .env      (facultatif : changer les mots de passe de test)
docker compose up -d
docker compose logs -f woo-setup     # attendre « WooCommerce prêt »
```

| Boutique | Site | Administration | Compte |
|---|---|---|---|
| WooCommerce | http://localhost:8080 | /wp-admin | admin / mot de passe de `.env` |

La boutique de test est en http : WooCommerce n'y accepte les clés REST passées dans l'adresse que parce que
`docker-compose.yml` déclare les appels d'API comme HTTPS (boutique locale uniquement, jamais en production).

## 2. WooCommerce : clés REST

1. WooCommerce > Réglages > Avancé > API REST > Ajouter une clé, permission **Lecture/Écriture**.
2. Poser `WOO_KEY_POC` et `WOO_SECRET_POC` (variables d'environnement Windows).
3. Créer quelques produits et une commande de test passée au statut « En cours » (`processing`).

## 3. Lancer le connecteur

1. Copier `Config.poc.example.json` en `Config.json` à côté de `SageConnector.exe`, adapter les chemins Sage.
2. Dans la société Sage de test : articles avec `AR_Publie`, une référence `PORT`, le client « WEB ».
3. Toujours commencer par une simulation :
   `SageConnector.exe --dry-run` puis sans l'option.
4. Licence de test : `Connector.LicenseTool keygen`, puis `issue` avec la société `POC_WOO`
   (voir README principal, section Licence).

## 4. Scénarios à rejouer (checklist du PoC)

| # | Scénario | Résultat attendu |
|---|---|---|
| 1 | Commande simple, articles connus | document de vente créé dans Sage, commande marquée importée |
| 2 | Même commande relancée | aucun doublon |
| 3 | Commande avec coupon, articles à plusieurs taux de TVA | remise répartie par ligne, total TTC égal à celui de la boutique |
| 4 | Article inconnu de Sage | rejet motivé dans le journal, rien créé |
| 5 | Arrêt du processus en cours de route, relance | reprise sans doublon |
| 6 | Modification de prix et de stock dans Sage | boutique à jour après le passage suivant |
| 7 | Licence échue | arrêt des flux avec message, rien de perdu |
| 8 | `--dry-run` | aucune écriture, ni Sage ni boutique |

## 5. Tout effacer

`docker compose down -v` supprime les conteneurs **et** les données de la boutique de test.
