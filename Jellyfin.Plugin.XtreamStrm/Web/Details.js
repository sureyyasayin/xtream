/*
 * Xtream STRM - film/dizi sayfasina ek bolum: bilgi satirlari (durum, tarihler, butce, ulke, ekip), yayin yerleri
 * ("Platformda ac" dugmeleri; LG TV'de servisin TV uygulamasini acar) ve serinin filmleri. Veri /XtreamStrm/Details/{id} ucundan; kartlar Jellyfin'in kendi kart ve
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
        '.xs-info-w{width:100%}' +
        '.xs-watch{display:inline-block;vertical-align:middle;margin:.25em .7em .35em 0;padding:.3em .9em .3em .3em;border-radius:.45em;background:rgba(128,128,128,.2);color:inherit;text-decoration:none;font-weight:500;line-height:2em;white-space:nowrap}' +
        '.xs-watch:hover,.xs-watch:focus{background:rgba(128,128,128,.4);outline:0}' +
        '.xs-watch img{width:2em;height:2em;border-radius:.35em;vertical-align:top;margin-right:.55em}' +
        '.xs-watch-x{padding-left:.9em}' +
        'button.xs-watch{border:0;font:inherit;cursor:pointer}' +
        '.layout-tv .xs-watch:focus{box-shadow:0 0 0 .16em currentColor}' +
        '.xs-watch-s{font-size:.85em;opacity:.8}' +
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
        if (data.providers && data.providers.length) {
            box.appendChild(providers(data.providers));
        }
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

    /** LG webOS'ta (resmi Jellyfin uygulamasi) sayfanin icinde de bulunan servis koprusu; baska TV'lerde yok. */
    function webOsBridge() {
        return typeof window.PalmServiceBridge === 'function';
    }

    // Cagri yaniti gelene kadar kopru nesnesi elde tutulur (yoksa yanit kaybolabilir).
    var pending = [];

    /**
     * Servisin TV uygulamasini ana ekraniyla acar (Netflix filmi dogrudan acma isteklerini LG TV'de yok sayiyor, 02.01.2027'de
     * dort bicim denendi). Sonuc dugmelerin altina yazilir.
     */
    function launchTvApp(p, status) {
        status.textContent = p.name + ' açılıyor…';
        var bridge = new window.PalmServiceBridge();
        pending.push(bridge);
        function done(text) {
            status.textContent = text;
            var i = pending.indexOf(bridge);
            if (i >= 0) {
                pending.splice(i, 1);
            }
        }
        bridge.onservicecallback = function (msg) {
            var r = {};
            try {
                r = JSON.parse(msg);
            } catch (e) {
                // bos yanit: basarisiz sayilir
            }
            if (r.returnValue) {
                done('');
            } else if (/exist|not found|no such/i.test(r.errorText || '')) {
                done(p.name + ' uygulaması bu televizyonda yüklü değil.');
            } else {
                done(p.name + ' açılamadı.');
            }
        };
        try {
            bridge.call('luna://com.webos.applicationManager/launch', JSON.stringify({
                id: p.tvApp,
                params: {}
            }));
        } catch (e) {
            done(p.name + ' açılamadı.');
        }
    }

    /**
     * Yayin yerleri: bilgisayar ve telefonda servisin sayfasini acan dugme; LG TV'de servisin TV uygulamasini acan dugme
     * (uygulama kimligi bilinmeyen servis ve LG disindaki TV'lerde duz ad).
     */
    function providers(list) {
        var tv = isTv();
        var apps = tv && webOsBridge();
        function usable(p) {
            return tv ? apps && !!p.tvApp : !!p.url;
        }
        var links = list.some(usable);
        var item = el('div', 'xs-info-i xs-info-w');
        item.appendChild(el('div', 'xs-info-l', links ? 'Aboneliğinle izle' : 'Türkiye\'de yayında'));
        if (!links) {
            item.appendChild(el('div', 'xs-info-v', list.map(function (p) { return p.name; }).join(', ')));
            return item;
        }
        var value = el('div', 'xs-info-v');
        var status = el('div', 'xs-watch-s');
        list.forEach(function (p) {
            var on = usable(p);
            var a = el(on ? (tv ? 'button' : 'a') : 'span', 'xs-watch' + (p.logo ? '' : ' xs-watch-x'));
            if (on && tv) {
                a.type = 'button';
                a.addEventListener('click', function () {
                    launchTvApp(p, status);
                });
            } else if (on) {
                a.href = p.url;
                a.target = '_blank';
                a.rel = 'noopener noreferrer';
                a.title = p.direct ? p.name + ' sayfasını aç' : p.name + ': TMDb izleme sayfası üzerinden';
            }
            if (p.logo) {
                var img = el('img');
                img.src = 'https://image.tmdb.org/t/p/w92' + p.logo;
                img.alt = '';
                img.loading = 'lazy';
                a.appendChild(img);
            }
            a.appendChild(document.createTextNode(p.name));
            value.appendChild(a);
        });
        item.appendChild(value);
        if (apps) {
            item.appendChild(status);
        }
        return item;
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
