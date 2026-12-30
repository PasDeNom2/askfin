# AskFin

Un onglet **Demande** dans Jellyfin, relié à un serveur de demandes Ask (Beflix).

On cherche un film, une série ou un anime, on le demande et on suit l'avancement sans quitter Jellyfin. Les demandes arrivent dans Ask, où elles se traitent comme d'habitude.

- Pas de deuxième connexion : chacun est reconnu avec son compte Jellyfin, avec son rôle et son quota Ask.
- Découvrir, recherche, choix des saisons et de la qualité, suivi des séries en cours, « Mes demandes » avec l'avancement.
- Ce que Jellyfin a déjà est marqué **Disponible**, avec un bouton « Regarder » : tes fichiers, mais aussi les titres que [MergerFin](https://github.com/AL1X0/mergerfin) apporte des serveurs de tes amis. Chacun ne voit que ce à quoi son compte a accès.
- Chaque qualité affiche sa taille totale avant l'envoi de la demande.
- La personne est prévenue dans Jellyfin, où qu'elle soit : demande acceptée, refusée, titre prêt à regarder.
- « Mes demandes » montre l'étape en cours, le pourcentage, le volume, le débit et le temps restant.
- Les applis qui gèrent Overseerr / Jellyseerr / Seerr peuvent s'y brancher : AskFin leur répond comme un Overseerr.
- Aucun fichier de Jellyfin n'est modifié : l'onglet est ajouté à la volée, et disparaît avec le greffon.
- Mises à jour en un clic depuis les réglages du greffon.

## Installation

Il faut Jellyfin 12.4 ou plus, et un serveur Ask qui connaît AskFin (`POST /api/askfin/session`).

1. **Tableau de bord → Greffons → Dépôts**, ajouter :

   ```text
   https://raw.githubusercontent.com/PasDeNom2/askfin/main/manifest.json
   ```
2. **Catalogue → AskFin → Installer**, puis redémarrer Jellyfin.
3. **Tableau de bord → AskFin** : mettre l'adresse du site de demandes en haut de la page (`https://ask.exemple.fr`, ou l'adresse locale `http://192.168.1.10:5000`), puis **Relier**. Si ça ne marche pas, la page dit à quelle étape ça bloque, pourquoi, et quoi faire.

## Où l'onglet apparaît

Dans le client web de Jellyfin et les applications qui l'affichent (navigateur, application Android et iOS officielles, Jellyfin Desktop). Les applications qui dessinent leur propre interface (Swiftfin, Infuse, Android TV, Kodi…) ne peuvent pas le montrer telles quelles.

Pour elles, le greffon décrit l'onglet sous une forme qu'une application peut dessiner elle-même : [docs/APPS.md](docs/APPS.md). L'interrupteur « afficher l'onglet » vaut aussi pour elles.

## Demander depuis une appli (Overseerr)

AskFin se présente comme un serveur Overseerr, à l'adresse même de Jellyfin. Dans une appli qui sait s'y relier (Streamyfin, Wholphin, SeerrClient…) :

1. ouvrir ses réglages Overseerr / Jellyseerr / Seerr ;
2. mettre **l'adresse de Jellyfin** (`https://jellyfin.exemple.fr`) ;
3. se connecter avec son compte **Jellyfin**.

Les demandes arrivent dans Ask comme les autres, avec les mêmes droits et le même quota. Une appli sans réglage Overseerr n'aura pas de bouton : c'est elle qui le dessine.

Il faut un Ask qui a l'API Overseerr (`GET /api/v1/status`). Absents : clé d'API, choix du profil Radarr/Sonarr, 4K à part, signalements, liste d'envies. La porte se ferme dans les réglages d'AskFin (**Les applis**).

## Sécurité

- Le navigateur ne parle qu'à Jellyfin ; l'adresse d'Ask ne lui est donnée que si elle est en https, pour le bouton « Traiter les demandes ».
- L'adresse est d'abord vérifiée sans rien envoyer : le jeton n'est présenté qu'à un site qui répond comme Ask.
- Le greffon présente à Ask le jeton Jellyfin de la personne, et Ask le fait vérifier par Jellyfin. Ne renseigne donc que ton propre serveur Ask.
- L'onglet ne peut relayer que ses propres actions : ni validation, ni réglages, ni comptes.
- Les applis Overseerr se connectent à Ask avec leur compte Jellyfin (`/api/v1`). Ask vérifie leurs droits à chaque appel et bloque les essais de mot de passe répétés ; valider y est possible, pour ceux qui en ont le droit.

## Compiler

```sh
cd plugin && docker build --target export -o type=local,dest=../dist .
```

## Licence

GPL-3.0. Le service de mise à jour vient de [MergerFin](https://github.com/AL1X0/mergerfin).
