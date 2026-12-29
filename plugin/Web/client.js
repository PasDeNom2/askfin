/* AskFin — l'onglet « Demande » du client web de Jellyfin.
 *
 * L'adresse fait foi : `#/home?askfin=1` montre l'onglet, tout autre endroit le cache. Le retour arrière, le
 * rechargement et les liens marchent donc d'eux-mêmes. */
(function () {
    'use strict';
    if (window.__askfin) return;
    window.__askfin = true;

    var HASH = '#/home?askfin=1';
    var STATUTS = {
        pending: 'En attente', approved: 'Acceptée', downloading: 'Téléchargement', available: 'Disponible',
        rejected: 'Refusée', failed: 'Échec', cancelled: 'Annulée'
    };
    var RANGEES = [['movie', 'Films du moment'], ['tv', 'Séries du moment'], ['anime', 'Animes populaires']];
    var TRACE = 'M14 10H3v2h11zm0-4H3v2h11zm4 8v-4h-2v4h-4v2h4v4h2v-4h4v-2zM3 16h7v-2H3z';
    var EN_COURS = ['pending', 'approved', 'downloading'];
    var base = new URL('..', document.currentScript.src).href;   // …/AskFin/ → la racine de Jellyfin
    var version = new URL(document.currentScript.src).searchParams.get('v') || '';

    var vue = null;          // le panneau
    var compte = null;       // l'utilisateur pour qui il a été dessiné
    var reglages = null;     // { name, manageUrl }
    var moi = null;          // le compte Ask
    var section = 'decouvrir';
    var minuteur = null;
    var nouvelles = [];      // les lignes non lues de la cloche d'Ask
    var veille = null;
    var tourRecherche = 0;

    // ---- Outils ----------------------------------------------------------

    function esc(v) {
        return String(v == null ? '' : v).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    }
    function image(url) { return /^https:\/\//.test(url || '') ? esc(url) : ''; }
    function s(n) { return n > 1 ? 's' : ''; }
    function virgule(n, d) { return n.toFixed(d).replace('.', ','); }
    function taille(octets) {
        octets = Number(octets) || 0;
        if (octets <= 0) return '';
        var go = octets / 1073741824;
        return go >= 1 ? virgule(go, go >= 100 ? 0 : 1) + ' Go' : Math.max(1, Math.round(octets / 1048576)) + ' Mo';
    }
    function duree(sec) {
        sec = Number(sec) || 0;
        if (sec <= 0) return '';
        if (sec < 60) return 'moins d’une minute';
        var min = Math.round(sec / 60);
        if (min < 60) return min + ' min';
        if (min >= 2880) return Math.round(min / 1440) + ' jours';
        return Math.floor(min / 60) + ' h' + (min % 60 ? ' ' + ('0' + min % 60).slice(-2) : '');
    }
    function icone(nom) { return '<span class="material-icons ' + nom + '" aria-hidden="true"></span>'; }
    function $(sel) { return vue.querySelector(sel); }
    function client() { return window.ApiClient; }
    function utilisateur() {
        try { return (client() && client().accessToken() && client().getCurrentUserId()) || null; } catch (e) { return null; }
    }

    function appel(chemin, methode, corps) {
        return fetch(base + 'AskFin/' + chemin, {
            method: methode || 'GET',
            headers: {
                Authorization: 'MediaBrowser Token="' + client().accessToken() + '"',
                'Content-Type': 'application/json'
            },
            body: methode && methode !== 'GET' ? JSON.stringify(corps || {}) : undefined
        }).then(function (r) {
            return r.json().catch(function () { return {}; }).then(function (d) {
                if (r.ok) return d;
                var e = new Error(d.error || 'Le serveur a répondu par une erreur (' + r.status + ').');
                e.status = r.status;
                e.panne = d.panne;                // la liaison avec Ask est coupée : inutile d'insister
                e.pourquoi = d.pourquoi;          // ces deux-là, seul un administrateur les reçoit
                e.solution = d.solution;
                throw e;
            });
        }, function () {
            var e = new Error('Jellyfin ne répond pas. Vérifie ta connexion, puis réessaie.');
            e.panne = true;
            throw e;
        });
    }
    function ask(chemin, methode, corps) { return appel('Ask/' + chemin, methode, corps); }

    /** Note sur chaque titre celui de Jellyfin qui lui correspond (`jellyfin`) : le disque, mais aussi les serveurs des amis (MergerFin). */
    function situer(liste) {
        var ids = function (type) {
            return liste.filter(function (m) { return m.media_type === type && /^\d+$/.test(String(m.tmdb_id || '')); })
                .map(function (m) { return m.tmdb_id; }).join(',');
        };
        var films = ids('movie'), series = ids('tv');
        if (!films && !series) return Promise.resolve(liste);
        return appel('Library?movie=' + films + '&tv=' + series).then(function (d) {
            liste.forEach(function (m) { m.jellyfin = (d[m.media_type] || {})[m.tmdb_id] || ''; });
            return liste;
        }, function () { return liste; });     // sans cette réponse, il reste ce qu'en dit Ask
    }
    function regarder(id, fort) {
        return id ? '<a class="askfin-bouton' + (fort ? ' askfin-bouton--fort' : '') + '" data-regarder href="#/details?id=' + esc(id) + '">'
            + icone('play_arrow') + 'Regarder</a>' : '';
    }

    function annonce(texte, erreur) {
        var n = document.createElement('div');
        n.className = 'askfin-annonce' + (erreur ? ' askfin-annonce--erreur' : '');
        n.setAttribute('role', 'status');
        n.textContent = texte;
        document.body.appendChild(n);
        setTimeout(function () { n.remove(); }, 6000);
    }
    function vide(texte) { return '<p class="askfin-vide">' + esc(texte) + '</p>'; }
    function attente() { return '<p class="askfin-vide"><span class="askfin-roue"></span></p>'; }

    function squelette() {
        return new Array(9).join('<span class="askfin-carte askfin-fantome"><span class="askfin-affiche"></span><span class="askfin-titre"></span></span>');
    }
    function panne(e) {
        return '<div class="askfin-panne" role="alert">' + icone('cloud_off') + '<h2>' + esc(e.pourquoi ? e.message : 'Les demandes sont indisponibles') + '</h2>'
            + '<p>' + esc(e.pourquoi || e.message) + '</p>' + (e.solution ? '<p><strong>À faire :</strong> ' + esc(e.solution) + '</p>' : '')
            + '<div class="askfin-actions"><button type="button" class="askfin-bouton askfin-bouton--fort" data-reessayer>' + icone('refresh') + 'Réessayer</button>'
            + (e.pourquoi ? '<a class="askfin-bouton" href="#/configurationpage?name=AskFin">' + icone('settings') + 'Réglages d’AskFin</a>' : '') + '</div></div>';
    }
    /** Ce qu'on montre à la place d'un contenu qui n'est pas venu. */
    function rate(e) { return e.panne ? panne(e) : vide(e.message); }

    // ---- Découvrir -------------------------------------------------------

    function pastille(m) {
        if (m.in_library || m.jellyfin) return ['Disponible', 'available'];
        if (m.request_status && m.request_status !== 'available') return [STATUTS[m.request_status] || '', m.request_status];
        if (m.request_status) return ['Disponible', 'available'];
        return null;
    }

    function carte(m) {
        var p = pastille(m);
        var img = image(m.poster);
        return '<button type="button" class="askfin-carte" data-type="' + esc(m.media_type) + '" data-id="' + esc(m.tmdb_id) + '">'
            + '<span class="askfin-affiche">' + (img ? '<img loading="lazy" alt="" src="' + img + '">' : icone('movie'))
            + (p ? '<span class="askfin-pastille askfin-pastille--' + esc(p[1]) + '">' + esc(p[0]) + '</span>' : '')
            + '</span><span class="askfin-titre">' + esc(m.title) + '</span>'
            + '<span class="askfin-sous">' + esc([m.year && m.year !== 'N/A' ? m.year : '', m.media_type === 'tv' ? 'Série' : 'Film']
                .filter(Boolean).join(' · ')) + '</span></button>';
    }

    // Un montage Fan-Kai n'a pas de fiche TMDb : il se demande depuis Ask.
    function demandables(liste) {
        return (liste || []).filter(function (m) {
            return (m.media_type === 'movie' || m.media_type === 'tv') && /^\d+$/.test(String(m.tmdb_id || ''));
        });
    }

    function dessinerRangees() {
        var zone = $('[data-zone=decouvrir]');
        zone.innerHTML = '<section class="askfin-une askfin-fantome" data-une></section>' + RANGEES.map(function (r) {
            return '<section class="askfin-rangee" data-rangee="' + r[0] + '" data-page="0"><h2>' + r[1] + '</h2>'
                + '<div class="askfin-piste">' + squelette() + '</div></section>';
        }).join('');
        RANGEES.forEach(function (r) { pageSuivante(zone.querySelector('[data-rangee=' + r[0] + ']')); });
    }

    /** Le premier film du moment qu'on peut encore demander, en grand. */
    function dessinerUne(liste) {
        var une = $('[data-une]');
        if (!une) return;
        var m = liste.filter(function (x) { return image(x.backdrop) && x.overview && !pastille(x); })[0];
        if (!m) { une.remove(); return; }
        une.classList.remove('askfin-fantome');
        une.style.backgroundImage = 'url("' + image(m.backdrop) + '")';
        une.innerHTML = '<div><p class="askfin-sous">Film du moment' + (/^\d+$/.test(m.year) ? ' · ' + esc(m.year) : '')
            + (m.rating ? ' · ★ ' + esc(String(m.rating).replace('.', ',')) : '') + '</p><h2>' + esc(m.title) + '</h2><p class="askfin-une-resume">' + esc(m.overview) + '</p>'
            + '<button type="button" class="askfin-bouton askfin-bouton--fort" data-ouvrir data-type="movie" data-id="' + esc(m.tmdb_id) + '">' + icone('add') + 'Demander</button></div>';
    }

    function pageSuivante(rangee) {
        if (rangee.dataset.occupee) return;
        rangee.dataset.occupee = '1';
        var piste = rangee.querySelector('.askfin-piste');
        var page = Number(rangee.dataset.page) + 1;
        ask('trending/' + rangee.dataset.rangee + '?page=' + page).then(function (d) {
            return situer(demandables(d.results)).then(function () { return d; });
        }).then(function (d) {
            if (!rangee.isConnected) return;
            var liste = demandables(d.results);
            if (page === 1 && rangee.dataset.rangee === 'movie') dessinerUne(liste);
            var html = liste.map(carte).join('');
            if (page < (d.total_pages || 1)) {
                html += '<button type="button" class="askfin-plus" data-plus>' + icone('chevron_right') + 'Voir plus</button>';
            }
            var bouton = piste.querySelector('[data-plus]');
            if (bouton) bouton.remove();
            if (page === 1) piste.innerHTML = html || vide('Rien à montrer.');
            else piste.insertAdjacentHTML('beforeend', html);
            rangee.dataset.page = page;
        }).catch(function (e) {
            if (!rangee.isConnected) return;
            if (page > 1) { annonce(e.message, true); return; }
            // Une seule explication, pas une par rangée.
            if (e.panne) { $('[data-zone=decouvrir]').innerHTML = panne(e); return; }
            piste.innerHTML = vide(e.message);
            if (rangee.dataset.rangee === 'movie') dessinerUne([]);
        }).then(function () { delete rangee.dataset.occupee; });
    }

    function chercher(q) {
        var tour = ++tourRecherche;
        var zone = $('[data-zone=decouvrir]');
        if (!q) { dessinerRangees(); return; }
        zone.innerHTML = '<div class="askfin-grille">' + squelette() + '</div>';
        ask('search?q=' + encodeURIComponent(q)).then(function (d) {
            return situer(demandables(d.results));
        }).then(function (liste) {
            if (tour !== tourRecherche) return;
            zone.innerHTML = liste.length ? '<div class="askfin-grille">' + liste.map(carte).join('') + '</div>'
                : vide('Aucun résultat pour « ' + q + ' ».');
        }).catch(function (e) { if (tour === tourRecherche) zone.innerHTML = rate(e); });
    }

    // ---- La fiche --------------------------------------------------------

    function fermerFiche() {
        var f = document.querySelector('.askfin-fond');
        if (!f) return;
        f.remove();
        if (f._retour && f._retour.isConnected) f._retour.focus();
    }

    function ouvrirFiche(type, id) {
        fermerFiche();
        var fond = document.createElement('div');
        fond.className = 'askfin-fond';
        fond._retour = document.activeElement;
        fond.innerHTML = '<div class="askfin-fiche" role="dialog" aria-modal="true" aria-label="Demander un titre" tabindex="-1">'
            + '<button type="button" class="askfin-fermer" data-fermer aria-label="Fermer">' + icone('close') + '</button>'
            + '<div data-corps>' + attente() + '</div></div>';
        fond.addEventListener('click', function (e) {
            if (e.target === fond || e.target.closest('[data-fermer]')) fermerFiche();
        });
        document.body.appendChild(fond);
        fond.firstChild.focus();
        var corps = fond.querySelector('[data-corps]');

        ask('details/' + type + '/' + id).then(function (m) {
            var params = new URLSearchParams({ ids: id, media_type: type, title: m.title || '', year: m.year || '' });
            m.media_type = type;
            m.tmdb_id = m.tmdb_id || id;
            return Promise.all([ask('api/media-status?' + params), situer([m])]).then(function (rep) {
                if (fond.isConnected) dessinerFiche(fond, corps, m, rep[0][id] || {});
            });
        }).catch(function (e) { corps.innerHTML = vide([e.message, e.pourquoi].filter(Boolean).join('. ')); });
    }

    function dessinerFiche(fond, corps, m, etat) {
        var serie = m.media_type === 'tv';
        var infos = [/^\d+$/.test(m.year) ? m.year : '', serie ? 'Série' : 'Film', m.runtime ? m.runtime + ' min' : '',
            m.rating ? '★ ' + String(m.rating).replace('.', ',') : '', (m.genres || []).slice(0, 3).join(', ')].filter(Boolean);
        var enVol = EN_COURS.indexOf(etat.request_status) >= 0;
        var possede = etat.in_library || etat.request_status === 'available';
        var bloque = enVol || (!serie && possede);
        // Visible dans Jellyfin sans être sur le disque : le serveur d'un ami. On le regarde, et on peut encore le demander.
        var chezAmi = !possede && !!m.jellyfin;
        var amis = (etat.chez_un_ami || []).filter(function (n) { return n !== 'un ami'; });
        var replie = chezAmi && !serie && !bloque;
        var decor = image(m.backdrop);

        corps.innerHTML = '<div class="askfin-decor"' + (decor ? ' style="background-image:url(&quot;' + decor + '&quot;)"' : '') + '></div>'
            + '<div class="askfin-entete">' + (image(m.poster) ? '<img alt="" src="' + image(m.poster) + '">' : '')
            + '<div><h2>' + esc(m.title) + '</h2><p class="askfin-sous">' + esc(infos.join(' · ')) + '</p>'
            + (chezAmi ? '<p class="askfin-etat askfin-etat--dispo">' + icone('check_circle') + 'Disponible dans Jellyfin'
                + (amis.length ? ', chez ' + esc(amis.join(' et ')) : '') + '.</p>' : '')
            + (enVol ? '<p class="askfin-etat">' + icone('schedule') + 'Déjà demandé : ' + esc(STATUTS[etat.request_status].toLowerCase()) + '.</p>'
                : possede ? '<p class="askfin-etat">' + icone('check_circle') + (serie ? 'Dans Jellyfin.' : 'Ce film est déjà dans Jellyfin.') + '</p>' : '')
            + '</div></div><p class="askfin-resume">' + esc(m.overview || 'Pas de résumé en français.') + '</p>'
            + (bloque ? '' : '<div data-formulaire' + (replie ? ' hidden' : '') + '>' + (serie ? '<div data-portee>' + attente() + '</div>' : '')
                + '<label class="askfin-champ">Qualité<select data-qualite><option value="">Automatique (recherche des sources…)</option></select></label>'
                + '<p class="askfin-aide" data-qualite-aide hidden></p>'
                + '<label class="askfin-champ">Un mot pour l’administrateur (facultatif)<textarea data-note rows="2" maxlength="500"></textarea></label></div>')
            + '<div class="askfin-actions">' + regarder(m.jellyfin, bloque || replie)
            + (replie ? '<button type="button" class="askfin-bouton" data-quand-meme>' + icone('add') + 'Demander quand même</button>' : '')
            + (bloque ? '' : '<button type="button" class="askfin-bouton askfin-bouton--fort" data-envoyer' + (replie ? ' hidden' : '') + '>' + icone('check') + 'Envoyer la demande</button>')
            + (m.airing && m.airing.ongoing ? '<button type="button" class="askfin-bouton" data-suivre' + (etat.subscribed ? ' disabled' : '') + '>'
                + icone('notifications') + (etat.subscribed ? 'Déjà suivi' : serie ? 'Suivre la série' : 'Suivre la sortie') + '</button>' : '')
            + '</div><p class="askfin-aide" data-quota></p>';

        var quota = moi && moi.quota;
        if (!bloque && quota && !quota.unlimited) {
            corps.querySelector('[data-quota]').textContent = 'Il te reste ' + String(quota.remaining_gb).replace('.', ',')
                + ' Go sur ' + String(quota.quota_gb).replace('.', ',') + ' ce mois-ci.';
        }

        var commun = {
            media_type: m.media_type, tmdb_id: m.tmdb_id, imdb_id: m.imdbID || '', title: m.title, year: m.year,
            poster_url: m.poster, overview: m.overview
        };
        var saisons = function () {
            if (!serie) return null;
            var choix = [].slice.call(corps.querySelectorAll('[data-saison]:checked')).map(function (c) { return Number(c.value); });
            var tout = corps.querySelector('[data-tout]');
            if (tout && !tout.checked) return choix;
            // Ask ne compte que le disque : ce qu'un ami a déjà en entier ne se redemande pas sans le dire.
            return (tout && corps._restantes) || 'all';
        };

        var suivre = corps.querySelector('[data-suivre]');
        if (suivre) {
            suivre.addEventListener('click', function () {
                suivre.disabled = true;
                ask('api/subscriptions', 'POST', commun).then(function () {
                    annonce('« ' + m.title + ' » est suivi : la suite arrivera toute seule.');
                    suivre.innerHTML = icone('notifications') + 'Déjà suivi';
                }).catch(function (e) { suivre.disabled = false; annonce(e.message, true); });
            });
        }
        if (bloque) return;

        if (serie) dessinerPortee(corps, m, function () { lireQualites(corps, commun, saisons()); });
        else if (!replie) lireQualites(corps, commun, null);
        else {
            corps.querySelector('[data-quand-meme]').addEventListener('click', function (e) {
                e.currentTarget.remove();
                corps.querySelector('[data-regarder]').classList.remove('askfin-bouton--fort');
                corps.querySelector('[data-formulaire]').hidden = corps.querySelector('[data-envoyer]').hidden = false;
                corps.querySelector('[data-qualite]').focus();
                lireQualites(corps, commun, null);
            });
        }

        var envoyer = corps.querySelector('[data-envoyer]');
        envoyer.addEventListener('click', function () {
            var portee = saisons();
            if (Array.isArray(portee) && !portee.length) { annonce(corps.querySelector('[data-tout]').checked ? 'Tout ce qui est sorti est déjà disponible dans Jellyfin.' : 'Choisis au moins une saison.', true); return; }
            envoyer.disabled = true;
            ask('api/requests', 'POST', Object.assign({}, commun, {
                seasons: portee, episodes: [], quality: corps.querySelector('[data-qualite]').value,
                note: corps.querySelector('[data-note]').value.trim()
            })).then(function (r) {
                annonce(r.message || 'Demande envoyée.');
                marquer(m, r.status || 'pending');
                fermerFiche();
                lireCompte();
                if (section === 'demandes') lireDemandes();
            }).catch(function (e) { envoyer.disabled = false; annonce(e.message, true); });
        });
    }

    /** Pose l'état sur les cartes déjà à l'écran, sans tout relire. */
    function marquer(m, statut) {
        if (!vue) return;
        vue.querySelectorAll('.askfin-carte[data-type="' + m.media_type + '"][data-id="' + m.tmdb_id + '"] .askfin-affiche').forEach(function (a) {
            var p = a.querySelector('.askfin-pastille');
            if (p) p.remove();
            a.insertAdjacentHTML('beforeend', '<span class="askfin-pastille askfin-pastille--' + esc(statut) + '">' + esc(STATUTS[statut]) + '</span>');
        });
    }

    function dessinerPortee(corps, m, change) {
        var zone = corps.querySelector('[data-portee]');
        var params = new URLSearchParams({ tmdb_id: m.tmdb_id, title: m.title || '', year: m.year || '', imdb_id: m.imdbID || '' });
        Promise.all([
            ask('api/couverture?' + params).catch(function () { return {}; }),
            m.jellyfin ? appel('Library/' + m.tmdb_id + '/Seasons').catch(function () { return {}; }) : {}
        ]).then(function (rep) {
            var c = rep[0], vues = rep[1];
            var lignes = c.connue ? c.saisons.map(function (x) {
                var reste = Math.max(0, x.sortis - x.presents);
                return {
                    n: x.season, fini: !reste, sortis: x.sortis, reste: reste,
                    detail: !x.sortis ? 'pas encore sortie' : !reste ? 'déjà là' : x.presents ? reste + ' épisode' + s(reste) + ' manquant' + s(reste)
                        : x.sortis + ' épisode' + s(x.sortis)
                };
            }) : (m.seasons_info || []).map(function (x) {
                return { n: x.season, fini: false, sortis: x.episodes, reste: x.episodes, detail: x.episodes + ' épisode' + s(x.episodes) };
            });
            var ailleurs = false;
            lignes.forEach(function (l) {
                if (l.fini || !l.sortis || (vues[l.n] || 0) < l.sortis) return;
                l.vue = ailleurs = true;
                l.detail = 'disponible';
            });
            var restantes = lignes.filter(function (l) { return !l.fini && !l.vue && l.sortis; });
            corps._restantes = ailleurs ? restantes.map(function (l) { return Number(l.n); }) : null;
            var manque = ailleurs ? restantes.reduce(function (t, l) { return t + l.reste; }, 0) : c.connue ? c.manquants.length : null;
            zone.innerHTML = '<fieldset class="askfin-champ"><legend>Que demander ?</legend>'
                + '<label class="askfin-choix"><input type="radio" name="askfin-portee" data-tout checked> Tout ce qui manque'
                + (manque === null ? '' : ' <small>' + (manque ? manque + ' épisode' + s(manque) : 'rien pour l’instant') + '</small>') + '</label>'
                + '<label class="askfin-choix"><input type="radio" name="askfin-portee"> Choisir les saisons</label>'
                + '<div class="askfin-saisons" hidden>' + lignes.map(function (l) {
                    return '<label class="askfin-choix"><input type="checkbox" data-saison value="' + Number(l.n) + '"' + (l.fini ? ' disabled' : '') + '> Saison '
                        + Number(l.n) + ' <small>' + esc(l.detail) + '</small></label>';
                }).join('') + '</div>' + (c.prochain_libelle ? '<p class="askfin-aide">Prochain épisode : ' + esc(c.prochain_libelle) + '</p>' : '') + '</fieldset>';
            var retard;
            zone.addEventListener('change', function () {
                zone.querySelector('.askfin-saisons').hidden = zone.querySelector('[data-tout]').checked;
                clearTimeout(retard);
                retard = setTimeout(change, 700);
            });
            change();
        });
    }

    function lireQualites(corps, commun, portee) {
        var choix = corps.querySelector('[data-qualite]');
        if (Array.isArray(portee) && !portee.length) { choix.options[0].textContent = 'Automatique'; return; }
        var aide = corps.querySelector('[data-qualite-aide]');
        var tour = corps._tour = (corps._tour || 0) + 1;
        choix.options[0].textContent = 'Automatique (recherche des sources…)';
        aide.hidden = true;
        ask('qualities/' + (/^tt\d+$/.test(commun.imdb_id) ? commun.imdb_id : ''), 'POST', {
            title: commun.title, media_type: commun.media_type, tmdb_id: commun.tmdb_id, year: commun.year, seasons: portee, episodes: [], pairs: []
        }).then(function (d) {
            if (tour !== corps._tour) return;
            var avant = choix.value;
            var offres = {};
            (d.offres || []).forEach(function (o) { offres[o.quality] = o; });
            var poids = function (q) { return offres[q] ? taille(offres[q].total) : ''; };
            var conseil = poids(d.recommended);
            choix.innerHTML = '<option value="">Automatique (conseillé)' + (conseil ? ' — environ ' + conseil : '') + '</option>' + (d.qualities || []).map(function (q) {
                return '<option value="' + esc(q) + '">' + esc(q) + (poids(q) ? ' — ' + esc(poids(q)) : '') + (q === d.recommended ? ' (conseillée)' : '') + '</option>';
            }).join('');
            choix.value = (d.qualities || []).indexOf(avant) >= 0 ? avant : '';
            var expliquer = function () {
                var o = offres[choix.value || d.recommended];
                var n = Number(d.episodes) || 1;
                aide.textContent = d.en_salle ? 'Pas encore sorti en ligne : la demande attendra la vraie version.'
                    : !(d.qualities || []).length ? 'Aucune source pour l’instant : la demande partira dès qu’un fichier apparaîtra.'
                    : o && o.total ? 'Taille totale : environ ' + taille(o.total)
                        + (commun.media_type === 'tv' && n > 1 ? ' (' + n + ' épisodes de ' + taille(o.unitaire) + ')' : '') + '.' : '';
                aide.hidden = !aide.textContent;
            };
            choix.onchange = expliquer;
            expliquer();
        }).catch(function () {
            if (tour === corps._tour) choix.options[0].textContent = 'Automatique';
        });
    }

    // ---- Mes demandes ----------------------------------------------------

    function portee(r) {
        if (r.media_type !== 'tv') return 'Film';
        var n = (r.episodes || []).length;
        if (n) return n + ' épisode' + s(n);
        if (!Array.isArray(r.seasons)) return 'Série complète';
        return 'Saison' + s(r.seasons.length) + ' ' + r.seasons.join(', ');
    }

    function detail(r, p) {
        if (r.status === 'pending') return 'En attente : un administrateur doit l’accepter.';
        if (EN_COURS.indexOf(r.status) >= 0 || r.attend_debrid) {
            var a = p && p.avancement;
            // « Téléchargement » tout court : l'étape en cours le dit déjà.
            return a ? [a.texte === 'Téléchargement' ? '' : a.texte, a.note].filter(Boolean).join(' · ') : r.status === 'approved' ? 'Acceptée, le téléchargement démarre' : 'En cours';
        }
        if (r.status === 'failed') return [r.error_message, r.guet].filter(Boolean).join(' ');
        if (r.status === 'rejected') return r.decision_note || '';
        return '';
    }

    /** Où en est la demande : Demandée → Acceptée → Téléchargement → Disponible. */
    function etapes(r, p) {
        var rang = { pending: 0, approved: 1, downloading: 2, available: 3 }[r.status];
        if (rang === undefined) return '';
        if (rang === 1 && p && p.avancement && p.avancement.cle !== 'recherche') rang = 2;
        return '<ol class="askfin-etapes">' + ['Demandée', 'Acceptée', 'Téléchargement', 'Disponible'].map(function (nom, i) {
            var fait = i < rang || rang === 3;
            return '<li class="' + (fait ? 'askfin-fait' : i === rang ? 'askfin-ici' : '') + '"' + (i === rang ? ' aria-current="step"' : '') + '>'
                + (fait ? icone('check') : '') + '<span>' + nom + '</span></li>';
        }).join('') + '</ol>';
    }

    /** La barre et ce qu'elle veut dire : part, volume, débit, temps restant. */
    function transfert(r, p) {
        if (!p || EN_COURS.indexOf(r.status) < 1 && !r.attend_debrid) return '';
        var a = p.avancement || {}, d = a.debrid;
        var pct = null, bouts = [];
        if (a.cle === 'debrid' && d && d.pourcent) {
            pct = d.pourcent;
            bouts = [d.taille_fmt ? (d.fait_fmt || '0 Mo') + ' sur ' + d.taille_fmt : '', d.debit_mbps ? virgule(d.debit_mbps / 8, 1) + ' Mo/s' : '', reste(d.eta_s)];
        } else if (r.status === 'downloading' && p.total) {
            pct = Number(p.progress) || 0;
            bouts = [p.downloaded_bytes && p.total_bytes ? taille(p.downloaded_bytes) + ' sur ' + taille(p.total_bytes) : '',
                p.speed_mbps ? virgule(p.speed_mbps / 8, 1) + ' Mo/s' : '', a.cle === 'transfert' ? reste(p.eta_s) : ''];
        }
        if (pct === null) return '';
        pct = Math.max(0, Math.min(100, Math.floor(pct)));
        return '<div class="askfin-barre" role="progressbar" aria-valuemin="0" aria-valuemax="100" aria-valuenow="' + pct + '"><span style="width:' + pct + '%"></span></div>'
            + '<p class="askfin-chiffres"><strong>' + pct + ' %</strong>' + bouts.filter(Boolean).map(function (b) { return '<span>' + esc(b) + '</span>'; }).join('') + '</p>';
    }
    function reste(sec) { return sec ? 'encore ' + duree(sec) : ''; }

    function lireDemandes() {
        clearTimeout(minuteur);
        var zone = $('[data-zone=demandes]');
        var qui = compte;
        Promise.all([ask('api/requests?scope=mine&limit=100'), ask('api/subscriptions')]).then(function (rep) {
            return situer(rep[0].requests || []).then(function () { return rep; });
        }).then(function (rep) {
            var liste = rep[0].requests || [];
            var vives = liste.filter(function (r) { return r.status === 'approved' || r.status === 'downloading' || r.attend_debrid; }).slice(0, 10);
            return Promise.all(vives.map(function (r) {
                return ask('api/requests/' + r.id + '/progress').catch(function () { return null; });
            })).then(function (progres) {
                if (!vue || compte !== qui) return;
                var par = {};
                vives.forEach(function (r, i) { par[r.id] = progres[i]; });
                dessinerDemandes(zone, liste, par, rep[1].items || []);
                if (visible() && section === 'demandes' && liste.some(function (r) { return EN_COURS.indexOf(r.status) >= 0; })) {
                    minuteur = setTimeout(lireDemandes, vives.length ? 4000 : 20000);
                }
            });
        }).catch(function (e) { if (vue && compte === qui) zone.innerHTML = rate(e); });
    }

    function dessinerDemandes(zone, liste, progres, suivis) {
        // Une question est posée : on ne redessine pas sous le doigt.
        if (zone.querySelector('[data-sur]')) return;
        var html = liste.map(function (r) {
            var p = progres[r.id];
            var img = image(r.poster_url);
            return '<article class="askfin-demande' + (r.status === 'cancelled' || r.status === 'rejected' ? ' askfin-demande--close' : '') + '"><span class="askfin-vignette">' + (img ? '<img loading="lazy" alt="" src="' + img + '">' : icone('movie')) + '</span>'
                + '<div class="askfin-demande-corps"><h3>' + esc(r.title) + ' <small>' + esc(r.year || '') + '</small></h3>'
                + '<p class="askfin-sous">' + esc([portee(r), r.quality, taille(r.actual_bytes || r.estimated_bytes)].filter(Boolean).join(' · ')) + '</p>'
                + (EN_COURS.indexOf(r.status) >= 0 ? etapes(r, p) : '') + transfert(r, p)
                + '<p class="askfin-aide">' + esc(detail(r, p)) + '</p></div>'
                + '<div class="askfin-demande-fin">' + (r.jellyfin && r.status !== 'available' && r.media_type === 'movie' ? '<span class="askfin-pastille askfin-pastille--available">Disponible</span>' : '')
                + '<span class="askfin-pastille askfin-pastille--' + esc(r.status) + '">' + esc(STATUTS[r.status] || r.status) + '</span>' + regarder(r.jellyfin)
                + (r.is_mine && r.status === 'pending' ? '<button type="button" class="askfin-bouton" data-action="cancel" data-req="' + r.id + '">Annuler</button>' : '')
                + (r.can_retry ? '<button type="button" class="askfin-bouton" data-action="retry" data-req="' + r.id + '">Relancer</button>' : '')
                + (r.vostfr_proposees || []).map(function (n) {
                    return '<button type="button" class="askfin-bouton" data-action="vostfr" data-req="' + r.id + '" data-saison-vo="' + Number(n) + '">Saison ' + Number(n) + ' en VOSTFR</button>';
                }).join('') + '</div></article>';
        }).join('');
        if (suivis.length) {
            html += '<h2>Mes suivis</h2>' + suivis.map(function (x) {
                var img = image(x.poster_url);
                return '<article class="askfin-demande"><span class="askfin-vignette">' + (img ? '<img loading="lazy" alt="" src="' + img + '">' : icone('movie')) + '</span>'
                    + '<div class="askfin-demande-corps"><h3>' + esc(x.title) + ' <small>' + esc(x.year || '') + '</small></h3>'
                    + '<p class="askfin-aide">' + (x.got_label ? 'Reçu jusqu’à ' + esc(x.got_label) : 'La suite arrivera dès sa sortie') + '</p></div>'
                    + '<div class="askfin-demande-fin"><button type="button" class="askfin-bouton" data-action="stop" data-sub="' + x.id + '">Ne plus suivre</button></div></article>';
            }).join('');
        }
        zone.innerHTML = html || '<div class="askfin-panne">' + icone('playlist_add') + '<h2>Tu n’as encore rien demandé</h2><p>Choisis un titre dans Découvrir : tu suivras son avancement ici.</p></div>';
    }

    function agir(b) {
        // Deux temps pour ce qui défait : le premier clic demande, le second fait.
        if ((b.dataset.action === 'cancel' || b.dataset.action === 'stop') && !b.hasAttribute('data-sur')) {
            var avant = b.textContent;
            b.setAttribute('data-sur', '');
            b.textContent = 'Confirmer ?';
            setTimeout(function () {
                if (b.isConnected && !b.disabled) { b.removeAttribute('data-sur'); b.textContent = avant; }
            }, 4000);
            return;
        }
        b.disabled = true;
        var envoi = b.dataset.action === 'stop' ? ask('api/subscriptions/' + b.dataset.sub, 'DELETE')
            : ask('api/requests/' + b.dataset.req + '/' + b.dataset.action, 'POST',
                b.dataset.saisonVo ? { saison: Number(b.dataset.saisonVo) } : {});
        envoi.then(function (r) { annonce(r.message || 'C’est fait.'); }, function (e) { annonce(e.message, true); })
            .then(function () { b.removeAttribute('data-sur'); lireDemandes(); });
    }

    // ---- Les nouvelles ---------------------------------------------------
    //
    //  Ask tient une cloche par personne : une ligne par titre, avec son dernier état. On la lit partout dans Jellyfin,
    //  pas seulement dans l'onglet : « Ta demande est acceptée » s'affiche là où la personne se trouve.

    var DIT = {
        request_created: ['Une demande à valider', 'playlist_add'], request_approved: ['Ta demande est acceptée', 'check_circle'],
        request_rejected: ['Ta demande est refusée', 'block'], download_started: ['Le téléchargement a commencé', 'file_download'],
        request_available: ['Prêt à regarder', 'play_circle_filled'], request_failed: ['Le téléchargement a échoué', 'error'],
        subscription_new: ['Du nouveau dans tes suivis', 'notifications'], subscription_done: ['Suivi terminé', 'notifications']
    };

    function dejaVu(valeur) {
        var cle = 'askfin-vu-' + compte;
        try {
            if (valeur) localStorage.setItem(cle, valeur);
            return localStorage.getItem(cle) || '';
        } catch (e) { return valeur || ''; }
    }

    function lireNouvelles() {
        clearTimeout(veille);
        var qui = compte;
        if (!qui) return;
        var suite = function () { if (compte === qui) veille = setTimeout(lireNouvelles, visible() ? 15000 : 45000); };
        if (document.hidden) { suite(); return; }
        ask('api/cloche').then(function (d) {
            if (compte !== qui) return;
            var toutes = (d.items || []).filter(function (n) { return !n.vu; });
            nouvelles = toutes.filter(function (n) { return DIT[n.evenement]; });
            nouvelles.etrangeres = toutes.length - nouvelles.length;
            var avant = dejaVu();
            var fraiches = nouvelles.filter(function (n) { return n.quand > avant; });
            if (fraiches.length) {
                dejaVu(fraiches.reduce(function (m, n) { return n.quand > m ? n.quand : m; }, avant));
                fraiches.slice(0, 3).reverse().forEach(notifier);
                if (vue && visible() && section === 'demandes') lireDemandes();
            }
            if (visible() && section === 'demandes') toutLu(); else compter();
        }).catch(function () { /* Ask ne répond pas : l'onglet le dira à qui l'ouvre */ }).then(suite);
    }

    /** Ce qui vient d'arriver, en haut à droite, où qu'on soit dans Jellyfin. */
    function notifier(n) {
        var pile = document.querySelector('.askfin-pile');
        if (!pile) {
            pile = document.createElement('div');
            pile.className = 'askfin-pile';
            pile.setAttribute('role', 'status');
            document.body.appendChild(pile);
        }
        var img = image(n.affiche);
        var gerer = n.evenement === 'request_created';
        var a = document.createElement('a');
        a.className = 'askfin-nouvelle askfin-nouvelle--' + esc(n.ton);
        a.href = gerer && reglages && reglages.manageUrl ? reglages.manageUrl + 'admin/requests' : HASH;
        if (gerer && reglages && reglages.manageUrl) { a.target = '_blank'; a.rel = 'noopener'; }
        a.innerHTML = (img ? '<img alt="" src="' + img + '">' : '') + '<span><strong>' + icone(DIT[n.evenement][1]) + esc(DIT[n.evenement][0]) + '</strong>'
            + '<span>' + esc(n.titre) + '</span>' + (n.detail && n.evenement !== 'request_approved' ? '<small>' + esc(n.detail) + '</small>' : '') + '</span>'
            + '<button type="button" aria-label="Fermer">' + icone('close') + '</button>';
        a.addEventListener('click', function (e) {
            if (e.target.closest('button')) e.preventDefault();
            else if (!gerer) section = 'demandes';
            a.remove();
            if (vue && !gerer && !e.defaultPrevented) montrerSection('demandes');
        });
        pile.appendChild(a);
        setTimeout(function () { a.remove(); }, 12000);
    }

    /** Le nombre de nouvelles, sur l'onglet et sur « Mes demandes ». */
    function compter() {
        var n = nouvelles.length ? String(Math.min(nouvelles.length, 99)) : '';
        document.querySelectorAll('.askfin-lien, .askfin-menu-lien, .askfin-menu, .askfin-onglet, #askfin [data-section=demandes]').forEach(function (e) {
            if (e.classList.contains('askfin-menu') && e.querySelector('.askfin-menu-lien')) return;
            if (n && e.getAttribute('data-nouvelles') !== n) e.setAttribute('data-nouvelles', n);
            else if (!n && e.hasAttribute('data-nouvelles')) e.removeAttribute('data-nouvelles');
        });
    }
    function toutLu() {
        // Une ligne d'intendance que l'onglet ne montre pas doit rester non lue dans Ask.
        if (nouvelles.length && !nouvelles.etrangeres) ask('api/cloche/vues', 'POST').catch(function () { /* au prochain passage */ });
        nouvelles = [];
        compter();
    }

    // ---- Le panneau ------------------------------------------------------

    function lireCompte() {
        var qui = compte;
        return ask('api/me').then(function (m) {
            if (!vue || compte !== qui) return;
            moi = m;
            var gerer = $('[data-gerer]');
            gerer.hidden = !(reglages.manageUrl && (m.permissions || []).indexOf('approve') >= 0);
            if (!gerer.hidden) gerer.href = reglages.manageUrl + 'admin/requests';
        }).catch(function () { /* la zone affichée dit déjà ce qui ne va pas */ });
    }

    function montrerSection(nom) {
        section = nom;
        clearTimeout(minuteur);
        vue.querySelectorAll('[data-section]').forEach(function (b) {
            b.setAttribute('aria-pressed', String(b.dataset.section === nom));
        });
        vue.querySelectorAll('[data-zone]').forEach(function (z) { z.hidden = z.dataset.zone !== nom; });
        $('.askfin-recherche').hidden = nom !== 'decouvrir';
        if (nom === 'demandes') { toutLu(); lireDemandes(); }
    }

    function creerVue() {
        vue = document.createElement('div');
        vue.id = 'askfin';
        vue.innerHTML = '<div class="askfin-tete"><div class="askfin-sections">'
            + '<button type="button" data-section="decouvrir">Découvrir</button><button type="button" data-section="demandes">Mes demandes</button></div>'
            + '<label class="askfin-recherche">' + icone('search') + '<input type="search" placeholder="Un film, une série, un anime…" aria-label="Chercher un titre à demander" autocomplete="off"></label>'
            + '<a class="askfin-bouton" data-gerer target="_blank" rel="noopener" hidden>' + icone('open_in_new') + 'Traiter les demandes</a></div>'
            + '<div data-zone="decouvrir"></div><div data-zone="demandes" hidden>' + attente() + '</div>';
        document.body.appendChild(vue);

        vue.addEventListener('click', function (e) {
            var b = e.target.closest('button');
            if (!b) return;
            if (b.dataset.section) montrerSection(b.dataset.section);
            else if (b.hasAttribute('data-reessayer')) {
                lireCompte();
                if (section === 'demandes') { $('[data-zone=demandes]').innerHTML = attente(); lireDemandes(); }
                else chercher($('.askfin-recherche input').value.trim());
            } else if (b.hasAttribute('data-ouvrir')) ouvrirFiche(b.dataset.type, b.dataset.id);
            else if (b.hasAttribute('data-plus')) pageSuivante(b.closest('.askfin-rangee'));
            else if (b.classList.contains('askfin-carte')) ouvrirFiche(b.dataset.type, b.dataset.id);
            else if (b.dataset.action) agir(b);
        });
        var retard;
        $('.askfin-recherche input').addEventListener('input', function (e) {
            clearTimeout(retard);
            retard = setTimeout(function () { chercher(e.target.value.trim()); }, 400);
        });
        lireCompte();
        dessinerRangees();
        montrerSection(section);
    }

    function detruireVue() {
        clearTimeout(minuteur);
        fermerFiche();
        if (vue) vue.remove();
        vue = null;
        moi = null;
        section = 'decouvrir';
    }

    // ---- L'onglet, le menu et l'adresse ----------------------------------

    function demandee() { return /^#\/home(\.html)?\?(.*&)?askfin=1(&|$)/.test(location.hash); }
    function visible() { return !!vue && !vue.hidden; }

    /** Copie un lien de Jellyfin : le nôtre en prend l'allure, thème compris. */
    function copier(modele, classe) {
        var a = modele.cloneNode(true);
        a.classList.remove('Mui-selected');
        a.classList.add(classe);
        a.setAttribute('href', HASH);
        a.removeAttribute('aria-current');
        var trace = a.querySelector('svg path');
        if (trace) trace.setAttribute('d', TRACE);
        return a;
    }

    /** L'affichage de Jellyfin 12 : la barre du haut, et le tiroir du téléphone. */
    function poserModerne() {
        var barre = document.querySelector('.MuiAppBar-root .MuiToolbar-root');
        var favoris = barre && barre.querySelector('a[href="#/home?tab=1"]');
        var pose = barre && barre.querySelector('.askfin-lien');
        // La fenêtre a changé de taille : l'icône devient un lien, ou l'inverse.
        if (pose && !!favoris === pose.hasAttribute('data-icone')) { pose.remove(); pose = null; }
        if (barre && !pose) {
            var recherche = barre.querySelector('a[href^="#/search"]');
            var a;
            if (favoris) {
                a = copier(favoris, 'askfin-lien');
                a.lastChild.textContent = reglages.name;
                favoris.parentNode.appendChild(a);
            } else if (recherche) {
                // Petit écran : les liens sont dans le tiroir, il reste la place d'une icône.
                a = copier(recherche, 'askfin-lien');
                a.setAttribute('data-icone', '');
                a.setAttribute('aria-label', reglages.name);
                a.title = reglages.name;
                recherche.before(a);
            }
        }
        // Toujours le dernier onglet, même quand Jellyfin ajoute ses bibliothèques après coup.
        pose = favoris && barre.querySelector('.askfin-lien');
        if (pose && pose.nextElementSibling) pose.parentNode.appendChild(pose);
        var modele = document.querySelector('.MuiDrawer-root li > a[href="#/home?tab=1"]');
        if (modele && !document.querySelector('.MuiDrawer-root .askfin-menu')) {
            var li = modele.parentNode.cloneNode(false);
            li.classList.add('askfin-menu');
            var lien = copier(modele, 'askfin-menu-lien');
            lien.querySelector('.MuiListItemText-primary').textContent = reglages.name;
            li.appendChild(lien);
            modele.parentNode.after(li);
        }
        var rangs = document.querySelectorAll('.MuiDrawer-root li > a[href*="topParentId="]');
        var dernier = rangs[rangs.length - 1], entree = document.querySelector('.MuiDrawer-root .askfin-menu');
        if (dernier && entree && dernier.parentNode.nextElementSibling !== entree) dernier.parentNode.after(entree);
    }

    /** L'ancien affichage : les onglets de l'accueil. */
    function poserOnglet() {
        var barre = document.querySelector('.headerTabs .emby-tabs-slider');
        if (!barre || !barre.offsetWidth || !/^#\/home/.test(location.hash) || barre.querySelector('.askfin-onglet')) return;
        var b = document.createElement('button');
        b.type = 'button';
        b.className = 'emby-tab-button emby-button askfin-onglet';
        b.innerHTML = '<div class="emby-button-foreground">' + esc(reglages.name) + '</div>';
        b.addEventListener('click', function (e) {
            e.stopPropagation();      // Jellyfin ne connaît pas cet onglet
            location.hash = HASH;
        });
        barre.appendChild(b);
        if (!barre._askfin) {
            barre._askfin = true;
            barre.addEventListener('click', function (e) {
                var autre = e.target.closest('.emby-tab-button');
                if (!autre || autre.classList.contains('askfin-onglet') || !demandee()) return;
                var i = Number(autre.dataset.index) || 0;
                location.hash = '#/home' + (i ? '?tab=' + i : '');
            }, true);
        }
    }

    function poserMenu() {
        var menu = document.querySelector('.mainDrawer .customMenuOptions');
        var entete = document.querySelector('.skinHeader .headerTop');
        if (!menu || !entete || !entete.offsetWidth || document.querySelector('.mainDrawer .askfin-menu')) return;
        menu.insertAdjacentHTML('beforebegin', '<a is="emby-linkbutton" class="navMenuOption lnkMediaFolder emby-button askfin-menu" href="' + HASH + '">'
            + '<span class="material-icons navMenuOptionIcon playlist_add" aria-hidden="true"></span><span class="navMenuOptionText">' + esc(reglages.name) + '</span></a>');
    }

    function placer() {
        var bas = 0;
        document.querySelectorAll('.skinHeader .headerTop, .skinHeader .headerTabs, .MuiAppBar-root').forEach(function (n) {
            var r = n.getBoundingClientRect();
            if (r.height) bas = Math.max(bas, r.bottom);
        });
        var haut = Math.round(bas) + 'px';
        if (vue.style.top !== haut) vue.style.top = haut;
    }

    function synchroniser() {
        var qui = utilisateur();
        if (qui !== compte) {
            detruireVue();
            compte = qui;
            reglages = null;
            nouvelles = [];
            clearTimeout(veille);
            document.querySelectorAll('.askfin-onglet, .askfin-lien, .askfin-menu, .askfin-nouvelle').forEach(function (n) { n.remove(); });
            if (qui) {
                appel('Tab').then(function (r) { if (compte === qui) { reglages = r; synchroniser(); lireNouvelles(); } }).catch(function () { /* pas d'onglet */ });
            }
        }
        var ouvert = !!(compte && reglages && demandee());
        document.documentElement.classList.toggle('askfin-ouvert', ouvert);
        if (compte && reglages) { poserModerne(); poserOnglet(); poserMenu(); compter(); }
        if (ouvert && !vue) creerVue();
        if (vue && vue.hidden === ouvert) {
            vue.hidden = !ouvert;
            if (!ouvert) { clearTimeout(minuteur); fermerFiche(); }
            else if (section === 'demandes') { toutLu(); lireDemandes(); }
        }
        if (ouvert) placer();
    }

    var prevu = false;
    function bientot() {
        if (prevu) return;
        prevu = true;
        setTimeout(function () { prevu = false; synchroniser(); }, 60);
    }

    var style = document.createElement('link');
    style.rel = 'stylesheet';
    style.href = base + 'AskFin/client.css?v=' + encodeURIComponent(version);
    document.head.appendChild(style);

    window.addEventListener('hashchange', bientot);
    window.addEventListener('popstate', bientot);
    window.addEventListener('resize', bientot);
    document.addEventListener('viewshow', bientot);
    document.addEventListener('visibilitychange', function () { if (!document.hidden && compte && reglages) lireNouvelles(); });
    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' && document.querySelector('.askfin-fond')) { e.stopPropagation(); fermerFiche(); }
    }, true);
    new MutationObserver(bientot).observe(document.documentElement, { childList: true, subtree: true });
    bientot();
})();
