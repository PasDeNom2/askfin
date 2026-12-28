# AskFin

Un onglet **Demande** dans Jellyfin, relié à un serveur de demandes Ask (Beflix).

On cherche un film, une série ou un anime, on le demande et on suit l'avancement sans quitter Jellyfin. Les demandes arrivent dans Ask, où elles se traitent comme d'habitude.

- Pas de deuxième connexion : chacun est reconnu avec son compte Jellyfin, avec son rôle et son quota Ask.
- Découvrir, recherche, choix des saisons et de la qualité, suivi des séries en cours, « Mes demandes » avec l'avancement.
- Aucun fichier de Jellyfin n'est modifié : l'onglet est ajouté à la volée, et disparaît avec le greffon.
- Mises à jour en un clic depuis les réglages du greffon.

## Installation

Il faut Jellyfin 12.4 ou plus, et un serveur Ask qui connaît AskFin (`POST /api/askfin/session`).

1. **Tableau de bord → Greffons → Dépôts**, ajouter :

   ```text
   https://raw.githubusercontent.com/PasDeNom2/askfin/main/manifest.json
   ```
2. **Catalogue → AskFin → Installer**, puis redémarrer Jellyfin.
3. **Tableau de bord → AskFin** : donner l'adresse d'Ask vue du serveur Jellyfin (par exemple `http://127.0.0.1:5000`), puis **Enregistrer et tester**.

## Où l'onglet apparaît

Dans le client web de Jellyfin et les applications qui l'affichent (navigateur, application Android et iOS officielles, Jellyfin Desktop). Les applications qui dessinent leur propre interface (Swiftfin, Infuse, Android TV, Kodi…) ne peuvent pas le montrer.

## Sécurité

- Le navigateur ne parle qu'à Jellyfin ; l'adresse interne d'Ask ne lui est jamais donnée.
- Le greffon présente à Ask le jeton Jellyfin de la personne, et Ask le fait vérifier par Jellyfin. Ne renseigne donc que ton propre serveur Ask.
- Seules les actions de l'onglet sont relayées. Valider une demande, les réglages, les comptes : rien de tout cela ne passe par Jellyfin.

## Compiler

```sh
cd plugin && docker build --target export -o type=local,dest=../dist .
```

## Licence

GPL-3.0. Le service de mise à jour vient de [MergerFin](https://github.com/AL1X0/mergerfin).
