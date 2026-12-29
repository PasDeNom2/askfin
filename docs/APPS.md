# L'onglet « Demande » dans les applications

Les applications qui dessinent leur propre interface (OptiFin) ne peuvent pas afficher l'onglet web. Pour elles, le greffon décrit l'onglet sous forme de **blocs** : l'application sait dessiner chaque sorte de bloc, le greffon décide de ce qu'il y a dedans.

Ajouter une rangée, une page, un bouton, un champ ou un statut se fait donc dans `plugin/Services/AppPages.cs`, sans mettre à jour les applications.

## Règles pour une application

1. Ignorer ce qu'elle ne connaît pas : bloc, champ, option, action, ton ou icône. Si un bloc inconnu porte `fallback` (une liste de blocs), dessiner ceux-là à la place.
2. Traiter `page`, `name`, `source` et `more` comme des textes opaques : les renvoyer tels quels, ne pas les construire. Seul `{q}` est à remplacer, par la recherche encodée pour une adresse.
3. Un champ absent vaut « rien à montrer ». N'afficher que des images en `https`.
4. Cacher l'onglet si `GET AskFin/App` ne répond pas 200, si `enabled` est faux, ou si `schema` dépasse celui qu'elle connaît.

## Règles pour le greffon

1. Ne jamais retirer un champ ni en changer le sens : en ajouter. `schema` n'augmente que si une ancienne application ne peut plus rien afficher.
2. Un nouveau type de bloc porte un `fallback` fait de blocs déjà connus.
3. Un formulaire doit rester valable si un champ inconnu n'est pas envoyé.

## Les appels

Tous demandent le jeton Jellyfin de la personne (`Authorization: MediaBrowser Token="…"`) et répondent en JSON.

| Appel | Réponse |
|---|---|
| `GET AskFin/App` | `schema`, `enabled`, `name`, `icon`, `pages` (`title`, `page`, `news` : porte le nombre de nouvelles), `search` (la page de recherche), `newsSeconds` |
| `GET AskFin/App/Page/{page}` | `title`, `blocks`, et parfois `refreshSeconds` (relire la page tant qu'elle est visible), `onShow` (action à lancer quand elle s'affiche) |
| `POST AskFin/App/Options/{source}` | corps : les valeurs du formulaire. Réponse : `value`, `options` |
| `POST AskFin/App/Do/{name}` | corps : les valeurs du formulaire, ou `{}`. Réponse : `ok`, `message`, `then` |
| `GET AskFin/App/News` | `count`, `items` (`when`, `title`, `subtitle`, `text`, `image`, `icon`, `tone`, `action`). Annoncer celles dont `when` dépasse la dernière annoncée |

`then` : `close` (fermer la page et relire la précédente), `reload` (relire la page), `none`.

Une panne d'Ask n'est pas une erreur HTTP : la page contient un bloc `error`, et une action répond `ok: false` avec un `message`.

## Les blocs

| `type` | Contenu |
|---|---|
| `search` | `placeholder`, `page` |
| `hero` | `title`, `subtitle`, `text`, `image`, `buttons` |
| `row` | une rangée d'affiches : `title`, `items`, `more` (page de la suite) |
| `grid` | une grille d'affiches : `items`, `more` (page dont la grille s'ajoute à la suite) |
| `header` | l'en-tête d'un titre : `title`, `subtitle`, `text`, `image`, `backdrop` |
| `notice` | une phrase mise en avant : `tone`, `icon`, `text` |
| `text` | `title`, `text` |
| `buttons` | `buttons` |
| `list` | `title`, `items` : `id`, `title`, `subtitle`, `text`, `image`, `badge`, `dimmed`, `steps` (`labels`, `current`), `progress` (`percent`, `text`), `buttons` |
| `form` | `title`, `text`, `help`, `fields`, `submit` (bouton), `collapsed` (le formulaire est replié derrière un bouton de ce nom) |
| `empty` | rien à montrer : `title`, `text` |
| `error` | `title`, `text`, `retry` |

Une affiche : `title`, `subtitle`, `image`, `badge` (`text`, `tone`), `action`.
Un bouton : `label`, `icon`, `primary`, `disabled`, `action`.
Les tons : `neutral`, `info`, `success`, `warning`, `danger`. Les icônes portent leur nom Material.

### Les champs

`choice` (un choix ; `display: menu` pour une liste déroulante), `multi` (plusieurs) et `text` (`max`, `lines`). Tous ont `id`, `label`, `value`.

- `options` : `value`, `label`, `hint` (à côté), `help` (sous le champ, quand l'option est choisie), `disabled`.
- `when` : `{ field, is }` : le champ n'est montré que si cet autre champ vaut cela.
- `source` : ses options se demandent à `Options/{source}`, à l'ouverture puis quand un champ de `dependsOn` change (attendre 700 ms). `loading` s'affiche pendant ce temps. Garder le choix de la personne s'il existe encore. Envoyer reste possible sans attendre.

Les valeurs s'envoient ensemble, par `id` : `{ "scope": "pick", "seasons": ["2"], "quality": "1080p", "note": "" }`.

### Les actions

| `type` | Effet |
|---|---|
| `open` | ouvrir `page` |
| `item` | ouvrir la fiche de l'élément Jellyfin `id` |
| `do` | appeler `Do/{name}`, après avoir posé la question `confirm` s'il y en a une |
| `web` | ouvrir l'adresse `url` dans le navigateur (sur une télé : un QR code) |
