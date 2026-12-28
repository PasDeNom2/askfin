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
        pending: 'En attente', approved: 'Validée', downloading: 'Téléchargement', available: 'Disponible',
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
    var tourRecherche = 0;

    // ---- Outils ----------------------------------------------------------

    function esc(v) {
        return String(v == null ? '' : v).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    }
    function image(url) { return /^https:\/\//.test(url || '') ? esc(url) : ''; }
    function s(n) { return n > 1 ? 's' : ''; }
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
                throw e;
            });
        }, function () { throw new Error('Jellyfin ne répond pas.'); });
    }
    function ask(chemin, methode, corps) { return appel('Ask/' + chemin, methode, corps); }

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

    // ---- Découvrir -------------------------------------------------------

    function pastille(m) {
        if (m.in_library) return ['Disponible', 'available'];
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
        zone.innerHTML = RANGEES.map(function (r) {
            return '<section class="askfin-rangee" data-rangee="' + r[0] + '" data-page="0"><h2>' + r[1] + '</h2>'
                + '<div class="askfin-piste">' + attente() + '</div></section>';
        }).join('');
        RANGEES.forEach(function (r) { pageSuivante(zone.querySelector('[data-rangee=' + r[0] + ']')); });
    }

    function pageSuivante(rangee) {
        if (rangee.dataset.occupee) return;
        rangee.dataset.occupee = '1';
        var piste = rangee.querySelector('.askfin-piste');
        var page = Number(rangee.dataset.page) + 1;
        ask('trending/' + rangee.dataset.rangee + '?page=' + page).then(function (d) {
            var html = demandables(d.results).map(carte).join('');
            if (page < (d.total_pages || 1)) {
                html += '<button type="button" class="askfin-plus" data-plus>' + icone('chevron_right') + 'Voir plus</button>';
            }
            var bouton = piste.querySelector('[data-plus]');
            if (bouton) bouton.remove();
            if (page === 1) piste.innerHTML = html || vide('Rien à montrer.');
            else piste.insertAdjacentHTML('beforeend', html);
            rangee.dataset.page = page;
        }).catch(function (e) {
            if (page === 1) piste.innerHTML = vide(e.message); else annonce(e.message, true);
        }).then(function () { delete rangee.dataset.occupee; });
    }

    function chercher(q) {
        var tour = ++tourRecherche;
        var zone = $('[data-zone=decouvrir]');
        if (!q) { dessinerRangees(); return; }
        zone.innerHTML = attente();
        ask('search?q=' + encodeURIComponent(q)).then(function (d) {
            if (tour !== tourRecherche) return;
            var liste = demandables(d.results);
            zone.innerHTML = liste.length ? '<div class="askfin-grille">' + liste.map(carte).join('') + '</div>'
                : vide('Aucun résultat pour « ' + q + ' ».');
        }).catch(function (e) { if (tour === tourRecherche) zone.innerHTML = vide(e.message); });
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
            return ask('api/media-status?' + params).then(function (etats) {
                if (fond.isConnected) dessinerFiche(fond, corps, m, etats[id] || {});
            });
        }).catch(function (e) { corps.innerHTML = vide(e.message); });
    }

    function dessinerFiche(fond, corps, m, etat) {
        var serie = m.media_type === 'tv';
        var infos = [/^\d+$/.test(m.year) ? m.year : '', serie ? 'Série' : 'Film', m.runtime ? m.runtime + ' min' : '',
            m.rating ? '★ ' + String(m.rating).replace('.', ',') : '', (m.genres || []).slice(0, 3).join(', ')].filter(Boolean);
        var enVol = EN_COURS.indexOf(etat.request_status) >= 0;
        var possede = etat.in_library || etat.request_status === 'available';
        var bloque = enVol || (!serie && possede);
        var decor = image(m.backdrop);

        corps.innerHTML = '<div class="askfin-decor"' + (decor ? ' style="background-image:url(&quot;' + decor + '&quot;)"' : '') + '></div>'
            + '<div class="askfin-entete">' + (image(m.poster) ? '<img alt="" src="' + image(m.poster) + '">' : '')
            + '<div><h2>' + esc(m.title) + '</h2><p class="askfin-sous">' + esc(infos.join(' · ')) + '</p>'
            + (enVol ? '<p class="askfin-etat">' + icone('schedule') + 'Déjà demandé : ' + esc(STATUTS[etat.request_status].toLowerCase()) + '.</p>'
                : possede ? '<p class="askfin-etat">' + icone('check_circle') + (serie ? 'Dans Jellyfin.' : 'Ce film est déjà dans Jellyfin.') + '</p>' : '')
            + ((etat.chez_un_ami || []).length ? '<p class="askfin-etat">' + icone('group') + 'Déjà visible dans Jellyfin, chez '
                + esc(etat.chez_un_ami.join(' et ')) + '.</p>' : '')
            + '</div></div><p class="askfin-resume">' + esc(m.overview || 'Pas de résumé en français.') + '</p>'
            + (bloque ? '' : (serie ? '<div data-portee>' + attente() + '</div>' : '')
                + '<label class="askfin-champ">Qualité<select data-qualite><option value="">Automatique (recherche des sources…)</option></select></label>'
                + '<p class="askfin-aide" data-qualite-aide hidden></p>'
                + '<label class="askfin-champ">Un mot pour l’administrateur (facultatif)<textarea data-note rows="2" maxlength="500"></textarea></label>')
            + '<div class="askfin-actions">'
            + (bloque ? '' : '<button type="button" class="askfin-bouton askfin-bouton--fort" data-envoyer>' + icone('send') + 'Envoyer la demande</button>')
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
            return !tout || tout.checked ? 'all' : choix;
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

        if (serie) dessinerPortee(corps.querySelector('[data-portee]'), m, function () { lireQualites(corps, commun, saisons()); });
        else lireQualites(corps, commun, null);

        var envoyer = corps.querySelector('[data-envoyer]');
        envoyer.addEventListener('click', function () {
            var portee = saisons();
            if (Array.isArray(portee) && !portee.length) { annonce('Choisis au moins une saison.', true); return; }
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

    function dessinerPortee(zone, m, change) {
        var params = new URLSearchParams({ tmdb_id: m.tmdb_id, title: m.title || '', year: m.year || '', imdb_id: m.imdbID || '' });
        ask('api/couverture?' + params).catch(function () { return {}; }).then(function (c) {
            var lignes = c.connue ? c.saisons.map(function (x) {
                var reste = Math.max(0, x.sortis - x.presents);
                return {
                    n: x.season, fini: !reste,
                    detail: !x.sortis ? 'pas encore sortie' : !reste ? 'déjà là' : x.presents ? reste + ' épisode' + s(reste) + ' manquant' + s(reste)
                        : x.sortis + ' épisode' + s(x.sortis)
                };
            }) : (m.seasons_info || []).map(function (x) {
                return { n: x.season, fini: false, detail: x.episodes + ' épisode' + s(x.episodes) };
            });
            var manque = c.connue ? c.manquants.length : null;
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
        if (Array.isArray(portee) && !portee.length) return;
        var choix = corps.querySelector('[data-qualite]');
        var aide = corps.querySelector('[data-qualite-aide]');
        var tour = corps._tour = (corps._tour || 0) + 1;
        choix.options[0].textContent = 'Automatique (recherche des sources…)';
        aide.hidden = true;
        ask('qualities/' + (/^tt\d+$/.test(commun.imdb_id) ? commun.imdb_id : ''), 'POST', {
            title: commun.title, media_type: commun.media_type, tmdb_id: commun.tmdb_id, year: commun.year, seasons: portee, episodes: [], pairs: []
        }).then(function (d) {
            if (tour !== corps._tour) return;
            var avant = choix.value;
            choix.innerHTML = '<option value="">Automatique (conseillé)</option>' + (d.qualities || []).map(function (q) {
                return '<option value="' + esc(q) + '">' + esc(q) + (q === d.recommended ? ' — conseillée' : '') + '</option>';
            }).join('');
            choix.value = (d.qualities || []).indexOf(avant) >= 0 ? avant : '';
            aide.textContent = d.en_salle ? 'Pas encore sorti en ligne : la demande attendra la vraie version.'
                : !(d.qualities || []).length ? 'Aucune source pour l’instant : la demande partira dès qu’un fichier apparaîtra.' : '';
            aide.hidden = !aide.textContent;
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
        if (r.status === 'pending') return 'En attente de validation';
        if (EN_COURS.indexOf(r.status) >= 0 || r.attend_debrid) {
            return (p && p.avancement && p.avancement.texte) || (r.status === 'approved' ? 'Validée, le téléchargement démarre' : 'En cours');
        }
        if (r.status === 'failed') return [r.error_message, r.guet].filter(Boolean).join(' ');
        if (r.status === 'rejected') return r.decision_note || '';
        return '';
    }

    function lireDemandes() {
        clearTimeout(minuteur);
        var zone = $('[data-zone=demandes]');
        var qui = compte;
        Promise.all([ask('api/requests?scope=mine&limit=100'), ask('api/subscriptions')]).then(function (rep) {
            var liste = rep[0].requests || [];
            var vives = liste.filter(function (r) { return r.status === 'approved' || r.status === 'downloading'; }).slice(0, 10);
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
        }).catch(function (e) { if (vue && compte === qui) zone.innerHTML = vide(e.message); });
    }

    function dessinerDemandes(zone, liste, progres, suivis) {
        // Une question est posée : on ne redessine pas sous le doigt.
        if (zone.querySelector('[data-sur]')) return;
        var html = liste.map(function (r) {
            var p = progres[r.id];
            var pct = r.status === 'downloading' && p ? Math.max(0, Math.min(100, Number(p.progress) || 0)) : null;
            var img = image(r.poster_url);
            return '<article class="askfin-demande"><span class="askfin-vignette">' + (img ? '<img loading="lazy" alt="" src="' + img + '">' : icone('movie')) + '</span>'
                + '<div class="askfin-demande-corps"><h3>' + esc(r.title) + ' <small>' + esc(r.year || '') + '</small></h3>'
                + '<p class="askfin-sous">' + esc(portee(r)) + '</p>'
                + (pct === null ? '' : '<div class="askfin-barre"><span style="width:' + pct + '%"></span></div>')
                + '<p class="askfin-aide">' + esc(detail(r, p)) + '</p></div>'
                + '<div class="askfin-demande-fin"><span class="askfin-pastille askfin-pastille--' + esc(r.status) + '">' + esc(STATUTS[r.status] || r.status) + '</span>'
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
        zone.innerHTML = html || vide('Tu n’as encore rien demandé.');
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
        if (nom === 'demandes') lireDemandes();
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
        montrerSection('decouvrir');
    }

    function detruireVue() {
        clearTimeout(minuteur);
        fermerFiche();
        if (vue) vue.remove();
        vue = null;
        moi = null;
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
                favoris.after(a);
            } else if (recherche) {
                // Petit écran : les liens sont dans le tiroir, il reste la place d'une icône.
                a = copier(recherche, 'askfin-lien');
                a.setAttribute('data-icone', '');
                a.setAttribute('aria-label', reglages.name);
                a.title = reglages.name;
                recherche.before(a);
            }
        }
        var modele = document.querySelector('.MuiDrawer-root li > a[href="#/home?tab=1"]');
        if (modele && !document.querySelector('.MuiDrawer-root .askfin-menu')) {
            var li = modele.parentNode.cloneNode(false);
            li.classList.add('askfin-menu');
            var lien = copier(modele, 'askfin-menu-lien');
            lien.querySelector('.MuiListItemText-primary').textContent = reglages.name;
            li.appendChild(lien);
            modele.parentNode.after(li);
        }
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
            document.querySelectorAll('.askfin-onglet, .askfin-lien, .askfin-menu').forEach(function (n) { n.remove(); });
            if (qui) {
                appel('Tab').then(function (r) { if (compte === qui) { reglages = r; synchroniser(); } }).catch(function () { /* pas d'onglet */ });
            }
        }
        var ouvert = !!(compte && reglages && demandee());
        document.documentElement.classList.toggle('askfin-ouvert', ouvert);
        if (compte && reglages) { poserModerne(); poserOnglet(); poserMenu(); }
        if (ouvert && !vue) creerVue();
        if (vue && vue.hidden === ouvert) {
            vue.hidden = !ouvert;
            if (!ouvert) { clearTimeout(minuteur); fermerFiche(); }
            else if (section === 'demandes') lireDemandes();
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
    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' && document.querySelector('.askfin-fond')) { e.stopPropagation(); fermerFiche(); }
    }, true);
    new MutationObserver(bientot).observe(document.documentElement, { childList: true, subtree: true });
    bientot();
})();
