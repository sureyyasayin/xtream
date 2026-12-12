/*
 * Xtream STRM - film/dizi sayfasina ek bolum: bilgi satirlari (durum, tarihler, butce, ulke, ekip, yayin yeri),
 * ve serinin filmleri. Veri /XtreamStrm/Details/{id} ucundan; kartlar Jellyfin'in kendi kart ve
 * kaydirma ogeleriyle cizilir (kumanda, tema ve tiklama aynen calisir). Kod ES5 (eski LG webOS).
 */
(function () {
    'use strict';

    if (window.__xtreamDetails) {
        return;
    }
    window.__xtreamDetails = true;

    var CSS =
        '.xs-info{display:-webkit-flex;display:flex;-webkit-flex-wrap:wrap;flex-wrap:wrap;margin:1.4em 0 .4em;padding:.9em 0 .2em;border-top:1px solid rgba(128,128,128,.28)}' +
        '.xs-info-i{box-sizing:border-box;width:33.33%;padding:0 1.6em .95em 0}' +
        '.xs-info-l{font-size:.82em;opacity:.65;margin-bottom:.18em}' +
        '.xs-info-v{font-weight:500;line-height:1.35;word-wrap:break-word;overflow-wrap:break-word}' +
        '.xs-info-n{width:100%;font-size:.82em;opacity:.7;padding-bottom:.6em}' +
        '.xs-info-n a{color:inherit;text-decoration:underline;margin-right:1.2em;display:inline-block;padding:.5em 0}' +
        '@media (max-width:50em){.layout-mobile .xs-info-i{width:50%;padding-right:1em}}' +
        '.xs-none .cardScalable{opacity:.38}.xs-none .cardText{opacity:.6}' +
        '.xs-here .cardScalable{box-shadow:0 0 0 .18em currentColor}';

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

    function currentId() {
        var m = /details\?(?:.*&)?id=([0-9a-f-]{32,36})/i.exec(location.hash || '');
        return m ? m[1].replace(/-/g, '').toLowerCase() : null;
    }

    function currentPage() {
        var pages = document.querySelectorAll('#itemDetailPage');
        for (var i = pages.length - 1; i >= 0; i--) {
            if (!pages[i].classList.contains('hide')) {
                return pages[i];
            }
        }
        return null;
    }

    function clean(page) {
        var old = page.querySelectorAll('.xs-detail');
        for (var i = 0; i < old.length; i++) {
            old[i].parentNode.removeChild(old[i]);
        }
    }

    function info(data) {
        var box = el('div', 'xs-info xs-detail');
        data.rows.forEach(function (r) {
            var item = el('div', 'xs-info-i');
            item.appendChild(el('div', 'xs-info-l', r.label));
            item.appendChild(el('div', 'xs-info-v', r.value));
            box.appendChild(item);
        });
        if (data.tmdb) {
            var note = el('div', 'xs-info-n');
            // TV'de dis baglanti acilamaz ve kumandayi oyalar.
            if (!isTv()) {
                var a = el('a', '', data.type === 'Movie' ? 'Letterboxd' : 'Serializd');
                a.href = data.type === 'Movie' ? 'https://letterboxd.com/tmdb/' + data.tmdb : 'https://www.serializd.com/show/' + data.tmdb;
                a.target = '_blank';
                a.rel = 'noopener noreferrer';
                note.appendChild(a);
            }
            note.appendChild(document.createTextNode('Bilgiler: TMDb'));
            box.appendChild(note);
        }
        return box;
    }

    function card(api, c) {
        var tv = isTv();
        var open = c.id && !c.here;
        var link = '#/details?id=' + c.id + '&serverId=' + api.serverId();
        var box = el(tv && open ? 'button' : 'div', 'card overflowPortraitCard'
            + (open ? (tv ? ' show-focus show-animation itemAction' : ' card-hoverable') : '')
            + (c.id ? '' : ' xs-none') + (c.here ? ' xs-here' : ''));
        if (open) {
            box.setAttribute('data-id', c.id);
            box.setAttribute('data-serverid', api.serverId());
            box.setAttribute('data-type', 'Movie');
            box.setAttribute('data-isfolder', 'false');
            if (tv) {
                box.type = 'button';
                box.setAttribute('data-action', 'link');
                box.setAttribute('aria-label', c.name);
            }
        }

        var scalable = el('div', 'cardScalable');
        var padder = el('div', 'cardPadder cardPadder-overflowPortrait');
        scalable.appendChild(padder);

        var image = el(!tv && open ? 'a' : 'div', 'cardImageContainer coveredImage cardContent' + (!tv && open ? ' itemAction' : ''));
        if (!tv && open) {
            image.href = link;
            image.setAttribute('data-action', 'link');
            image.setAttribute('aria-label', c.name);
        }
        var url = c.id && c.tag
            ? api.getScaledImageUrl(c.id, { type: 'Primary', maxWidth: 400, quality: 90, tag: c.tag })
            : (c.poster ? 'https://image.tmdb.org/t/p/w342' + c.poster : '');
        if (url) {
            image.style.backgroundImage = 'url("' + url + '")';
        } else {
            var icon = el('span', 'cardImageIcon material-icons movie');
            icon.setAttribute('aria-hidden', 'true');
            padder.appendChild(icon);
        }
        scalable.appendChild(image);

        var inner = el('div', 'cardBox cardBox-bottompadded');
        inner.appendChild(scalable);
        var first = el('div', 'cardText cardTextCentered cardText-first');
        first.appendChild(el('bdi', '', c.name));
        inner.appendChild(first);
        var second = el('div', 'cardText cardTextCentered cardText-secondary');
        second.appendChild(el('bdi', '', c.here ? 'Bu film' : c.id ? (c.year || '') : ((c.year ? c.year + ' · ' : '') + (c.soon ? 'Yakında' : 'Kütüphanede yok'))));
        inner.appendChild(second);
        box.appendChild(inner);
        return box;
    }

    /** Jellyfin'in "Benzerleri" satiriyla ayni yapi; is="..." ogeleri innerHTML ile kurulur (polyfill'li cihazlarda da calissin). */
    function row(api, title, cards) {
        var s = el('div', 'verticalSection detailVerticalSection emby-scroller-container xs-detail');
        s.innerHTML = '<h2 class="sectionTitle sectionTitle-cards padded-right"></h2>'
            + '<div is="emby-scroller" class="padded-top-focusscale padded-bottom-focusscale no-padding" data-centerfocus="true">'
            + '<div is="emby-itemscontainer" class="scrollSlider focuscontainer-x itemsContainer"></div></div>';
        s.querySelector('h2').textContent = title;
        var list = s.querySelector('.itemsContainer');
        cards.forEach(function (c) {
            list.appendChild(card(api, c));
        });
        return s;
    }

    function render(page, api, data) {
        clean(page);
        var group = page.querySelector('.itemDetailsGroup');
        if (group && data.rows && data.rows.length) {
            group.parentNode.insertBefore(info(data), group.nextSibling);
        }

        var similar = page.querySelector('#similarCollapsible');
        if (similar && data.collection) {
            similar.parentNode.insertBefore(row(api, data.collection.name || 'Serinin filmleri', data.collection.items), similar);
        }
    }

    function check() {
        var id = currentId();
        var page = id && window.ApiClient && currentPage();
        if (!page || page.__xsDetail === id) {
            return;
        }
        if (!document.getElementById('xs-detail-css')) {
            var style = el('style', '', CSS);
            style.id = 'xs-detail-css';
            document.head.appendChild(style);
        }

        clean(page);
        page.__xsDetail = id;
        var api = window.ApiClient;
        api.getJSON(api.getUrl('XtreamStrm/Details/' + id)).then(function (data) {
            // Yanit gelene kadar baska film acilmis olabilir.
            if (page.__xsDetail === id) {
                render(page, api, data);
            }
        }, function () {
            // Uc yoksa ya da oturum dusmusse sayfa Jellyfin'deki gibi kalir.
        });
    }

    document.addEventListener('viewshow', check);
    window.addEventListener('hashchange', check);
    setInterval(check, 1000);
})();
