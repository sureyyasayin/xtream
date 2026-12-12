/*
 * Xtream STRM - ana sayfada favori dizilere son gelen, izlenmemis bolumler. Veri /XtreamStrm/FavoriteEpisodes
 * ucundan; satir Jellyfin'in "Siradaki" satiriyla ayni ogelerden kurulur ve onun altina konur (kumanda, tema ve
 * tiklama aynen calisir). Yeni bolum yoksa satir hic eklenmez. Kod ES5 (eski LG webOS).
 */
(function () {
    'use strict';

    if (window.__xtreamFavoriteEpisodes) {
        return;
    }
    window.__xtreamFavoriteEpisodes = true;

    var TITLE = 'Favorilerimden yeni bölümler';
    var REFRESH = 10 * 60 * 1000;
    // Jellyfin'in kullanici secmediyse kullandigi sira.
    var DEFAULTS = ['smalllibrarytiles', 'resume', 'resumeaudio', 'resumebook', 'livetv', 'nextup', 'latestmedia', 'none', 'none', 'none'];

    var request = 0;
    var shown = null; // { user, box, key, at }: cizilen satir
    var stale = true;

    function el(tag, cls, text) {
        var n = document.createElement(tag);
        if (cls) {
            n.className = cls;
        }
        if (text) {
            n.textContent = text;
        }
        return n;
    }

    function isTv() {
        return document.documentElement.classList.contains('layout-tv');
    }

    /** Gorunen ana sayfanin bolumleri; baska sayfadaysa null. */
    function homeBox() {
        var all = document.querySelectorAll('.homeSectionsContainer');
        for (var i = all.length - 1; i >= 0; i--) {
            if (all[i].offsetParent && all[i].querySelector('.section0')) {
                return all[i];
            }
        }
        return null;
    }

    function daysAgo(seconds) {
        var then = new Date(seconds * 1000);
        var now = new Date();
        var days = Math.round((new Date(now.getFullYear(), now.getMonth(), now.getDate())
            - new Date(then.getFullYear(), then.getMonth(), then.getDate())) / 86400000);
        return days <= 0 ? 'bugün' : days === 1 ? 'dün' : days + ' gün önce';
    }

    function line(text, cls) {
        var d = el('div', 'cardText cardTextCentered ' + cls);
        d.appendChild(el('bdi', '', text));
        return d;
    }

    function card(api, e) {
        var tv = isTv();
        var number = (e.Season != null ? 'S' + e.Season + ':' : '') + (e.Episode != null ? 'E' + e.Episode : '');
        var label = e.Series + ' ' + number;
        var box = el(tv ? 'button' : 'div', 'card overflowBackdropCard' + (tv ? ' show-focus show-animation itemAction' : ' card-hoverable'));
        var data = { id: e.Id, serverid: api.serverId(), type: 'Episode', mediatype: 'Video', isfolder: 'false', positionticks: e.Position || 0 };
        Object.keys(data).forEach(function (k) {
            box.setAttribute('data-' + k, data[k]);
        });
        if (tv) {
            box.type = 'button';
            box.setAttribute('data-action', 'link');
            box.setAttribute('aria-label', label);
        }

        var scalable = el('div', 'cardScalable');
        var padder = el('div', 'cardPadder cardPadder-overflowBackdrop');
        scalable.appendChild(padder);

        var image = el(tv ? 'div' : 'a', 'cardImageContainer coveredImage cardContent' + (tv ? '' : ' itemAction'));
        if (!tv) {
            image.href = '#/details?id=' + e.Id + '&serverId=' + api.serverId();
            image.setAttribute('data-action', 'link');
            image.setAttribute('aria-label', label);
        }
        if (e.Image) {
            image.style.backgroundImage = 'url("' + api.getScaledImageUrl(e.Image.Id, { type: e.Image.Type, maxWidth: 640, quality: 90, tag: e.Image.Tag }) + '")';
        } else {
            var icon = el('span', 'cardImageIcon material-icons tv');
            icon.setAttribute('aria-hidden', 'true');
            padder.appendChild(icon);
        }
        if (e.Count > 1) {
            var marks = el('div', 'cardIndicators');
            marks.appendChild(el('div', 'countIndicator indicator', String(e.Count)));
            image.appendChild(marks);
        }
        if (e.Percent > 0 && e.Percent < 100) {
            var foot = el('div', 'innerCardFooter fullInnerCardFooter innerCardFooterClear itemProgressBar');
            foot.innerHTML = '<div class="itemProgressBarForeground" style="width:' + Number(e.Percent) + '%"></div>';
            image.appendChild(foot);
        }
        scalable.appendChild(image);

        if (document.documentElement.classList.contains('layout-desktop')) {
            var over = el('div', 'cardOverlayContainer itemAction');
            over.setAttribute('data-action', 'link');
            over.innerHTML = '<button is="paper-icon-button-light" class="cardOverlayButton cardOverlayButton-hover itemAction paper-icon-button-light cardOverlayFab-primary" data-action="resume" title="Oynat">'
                + '<span class="material-icons cardOverlayButtonIcon cardOverlayButtonIcon-hover play_arrow" aria-hidden="true"></span></button>';
            scalable.appendChild(over);
        }

        var inner = el('div', 'cardBox cardBox-bottompadded');
        inner.appendChild(scalable);
        inner.appendChild(line(e.Series, 'cardText-first'));
        inner.appendChild(line(number + (e.Name ? ' - ' + e.Name : ''), 'cardText-secondary'));
        inner.appendChild(line((e.Count > 1 ? e.Count + ' yeni bölüm · ' : 'Yeni bölüm · ') + daysAgo(e.Added), 'cardText-secondary'));
        box.appendChild(inner);
        return box;
    }

    /** is="..." ogeleri innerHTML ile kurulur (polyfill'li cihazlarda da calissin). */
    function row(api, items) {
        var s = el('div', 'verticalSection emby-scroller-container xs-favnew');
        s.innerHTML = '<div class="sectionTitleContainer sectionTitleContainer-cards padded-left">'
            + '<h2 class="sectionTitle sectionTitle-cards"></h2></div>'
            + '<div is="emby-scroller" class="padded-top-focusscale padded-bottom-focusscale" data-centerfocus="true">'
            + '<div is="emby-itemscontainer" class="itemsContainer scrollSlider focuscontainer-x"></div></div>';
        s.querySelector('h2').textContent = TITLE;
        var list = s.querySelector('.itemsContainer');
        items.forEach(function (e) {
            list.appendChild(card(api, e));
        });
        return s;
    }

    /** Satirin ardindan gelecegi bolum: "Siradaki"; ana sayfada yoksa "Izlemeye devam et", o da yoksa kutuphaneler. */
    function anchor(box, prefs) {
        var order = DEFAULTS.map(function (d, i) {
            var v = prefs['homesection' + i] || d;
            return v === 'folders' ? DEFAULTS[0] : v;
        });
        // Jellyfin TV'de kutuphane satirini her zaman gosterir.
        if (isTv() && order.indexOf('smalllibrarytiles') < 0 && order.indexOf('librarybuttons') < 0) {
            order.unshift('smalllibrarytiles');
        }
        var wanted = ['nextup', 'resume', 'smalllibrarytiles', 'librarybuttons'];
        for (var i = 0; i < wanted.length; i++) {
            var at = order.indexOf(wanted[i]);
            var found = at >= 0 && box.querySelector('.section' + at);
            if (found) {
                return found;
            }
        }
        return box.querySelector('.section0');
    }

    function remove(box) {
        var old = box.querySelectorAll('.xs-favnew');
        for (var i = 0; i < old.length; i++) {
            old[i].parentNode.removeChild(old[i]);
        }
    }

    function draw(api, box, items, prefs, user) {
        var key = JSON.stringify(items) + isTv() + new Date().toDateString();
        var old = box.querySelector('.xs-favnew');
        // Degisiklik yoksa dokunulmaz: kumandanin secimi ve kaydirma yeri bozulmasin.
        if (!(shown && shown.box === box && shown.key === key && (old || !items.length))) {
            var focused = old && old.contains(document.activeElement) ? document.activeElement.getAttribute('data-id') : null;
            remove(box);
            if (items.length) {
                var after = anchor(box, prefs);
                var s = row(api, items);
                after.parentNode.insertBefore(s, after.nextSibling);
                if (focused) {
                    var again = s.querySelector('.card[data-id="' + focused + '"]') || s.querySelector('.card');
                    again.focus();
                }
            }
        }
        shown = { user: user, box: box, key: key, at: Date.now(), drawn: items.length > 0 };
    }

    function check() {
        var box = window.ApiClient && homeBox();
        if (!box) {
            return;
        }
        var api = window.ApiClient;
        var user = api.getCurrentUserId && api.getCurrentUserId();
        if (!user || (!stale && shown && shown.box === box && shown.user === user && Date.now() - shown.at < REFRESH
            && (!shown.drawn || box.querySelector('.xs-favnew')))) {
            return;
        }
        stale = false;
        var mine = ++request;
        // Yanit gecikirse her saniye yeniden sorulmasin.
        shown = { user: user, box: box, key: shown && shown.box === box ? shown.key : '', at: Date.now(), drawn: false };
        Promise.all([
            api.getJSON(api.getUrl('XtreamStrm/FavoriteEpisodes')),
            api.getJSON(api.getUrl('DisplayPreferences/usersettings', { userId: user, client: 'emby' })).then(null, function () {
                return {};
            })
        ]).then(function (r) {
            if (mine === request && box.querySelector('.section0')) {
                draw(api, box, r[0] || [], (r[1] && r[1].CustomPrefs) || {}, user);
            }
        }, function () {
            // Uc yoksa ya da oturum dusmusse ana sayfa Jellyfin'deki gibi kalir.
        });
    }

    function refresh() {
        stale = true;
        check();
    }

    document.addEventListener('viewshow', refresh);
    window.addEventListener('hashchange', refresh);
    setInterval(check, 1000);
})();
