/*
 * Xtream STRM - tema secimi. Sunucunun varsayilan temasini ya da bu cihazda secileni uygular,
 * kullanici ayarlari sayfasina secim listesini ekler ve secilen afisin rengini arka plana yansitir.
 * Kod ES5 (eski LG webOS). Bicimler Themes.css'te.
 */
(function () {
    'use strict';

    if (window.__xtreamThemes) {
        return;
    }
    window.__xtreamThemes = true;

    var KEY = 'xtreamTema';
    var DEFAULT = (window.__xtreamLiveRemoteCfg || {}).theme || 'dinamik';

    // fx null ise Jellyfin'in kendi gorunumu kalir. bg/bg2/a/b/r yalnizca secim listesindeki kucuk resim icindir.
    var THEMES = [
        { id: 'performans', name: 'Performans', fx: '', bg: '#0d0e11', bg2: '#0d0e11', a: '#00a4dc', b: '#00a4dc', r: 2,
            text: 'En hızlısı. Gölge ve hareket yok; TV ve eski cihazlar için.' },
        { id: 'dinamik', name: 'Dinamik', fx: 'motion ambient', bg: '#0b0d13', bg2: '#1d2a4a', a: '#00a4dc', b: '#aa5cc3', r: 5,
            text: 'Arka plan, seçtiğiniz afişin rengine bürünür.' },
        { id: 'solen', name: 'Görsel Şölen', fx: 'motion ambient aurora glass', bg: '#0b0716', bg2: '#4a1c5e', a: '#ff5cab', b: '#7a6bff', r: 7,
            text: 'Gezen ışıklar, parlayan kartlar, buzlu cam. Güçlü cihazlar için.' },
        { id: 'sinema', name: 'Sinema', fx: 'motion spot', bg: '#000', bg2: '#000', a: '#e8b64c', b: '#f6d68f', r: 1,
            text: 'Siyah salon, altın ışık. Seçtiğiniz afiş aydınlanır, diğerleri kararır.' },
        { id: 'cam', name: 'Buzlu Cam', fx: 'motion ambient glass', bg: '#0f1620', bg2: '#2c4258', a: '#9edcff', b: '#c9b8ff', r: 6,
            text: 'Yarı saydam paneller, yumuşak renkler.' },
        { id: 'gece', name: 'Gece Mavisi', fx: 'motion', bg: '#08101f', bg2: '#152748', a: '#7db2ff', b: '#8ee3ff', r: 4,
            text: 'Gözü yormayan lacivert.' },
        { id: 'zumrut', name: 'Zümrüt', fx: 'motion', bg: '#06120e', bg2: '#10382a', a: '#3ad696', b: '#c8e66a', r: 4,
            text: 'Koyu yeşil, sakin.' },
        { id: 'gunbatimi', name: 'Gün Batımı', fx: 'motion', bg: '#150a12', bg2: '#5a1f30', a: '#ff9457', b: '#ff5577', r: 6,
            text: 'Sıcak turuncu ve mercan.' },
        { id: 'sade', name: 'Sade', fx: '', bg: '#121212', bg2: '#121212', a: '#fff', b: '#fff', r: 1,
            text: 'Siyah beyaz, süssüz.' },
        { id: 'klasik', name: 'Klasik', fx: null, bg: '#101010', bg2: '#101010', a: '#00a4dc', b: '#00a4dc', r: 1,
            text: 'Jellyfin\'in kendi görünümü.' }
    ];

    var root = document.documentElement;
    var picked = null;

    function find(id) {
        for (var i = 0; i < THEMES.length; i++) {
            if (THEMES[i].id === id) {
                return THEMES[i];
            }
        }
        return null;
    }

    try {
        picked = find(localStorage.getItem(KEY));
    } catch (e) {
        // Depo kapaliysa sunucunun varsayilani kullanilir.
    }

    function current() {
        return picked || find(DEFAULT) || find('dinamik');
    }

    function has(fx) {
        return (' ' + (root.getAttribute('data-xs-fx') || '') + ' ').indexOf(' ' + fx + ' ') >= 0;
    }

    function apply() {
        var t = current();
        // Kullanici Jellyfin'de "Acik" temayi sectiyse koyu tema ustune yazilmaz.
        if (t.fx === null || root.getAttribute('data-theme') === 'light') {
            root.removeAttribute('data-xs');
            root.removeAttribute('data-xs-fx');
            return;
        }
        root.setAttribute('data-xs', t.id);
        root.setAttribute('data-xs-fx', t.fx);
    }

    apply();
    if (window.MutationObserver) {
        new MutationObserver(apply).observe(root, { attributes: true, attributeFilter: ['data-theme'] });
    }

    // ---------- Secilen afisin rengi arka planda ----------

    var lights = null;
    var front = 0;
    var lastUrl = '';
    var colorTimer = null;
    var colors = {};

    /** Iki isik katmani: renk degisirken biri sonerken digeri belirir (yalnizca opacity; TV'de de akici). */
    function ensureLights() {
        if (lights && document.body.contains(lights[0])) {
            return lights;
        }
        var bg = document.querySelector('.backgroundContainer');
        if (!bg) {
            return null;
        }
        var box = document.createElement('div');
        box.className = 'xs-amb';
        box.setAttribute('aria-hidden', 'true');
        box.innerHTML = '<div class="xs-amb-aurora"></div><div class="xs-amb-light"></div><div class="xs-amb-light"></div>';
        bg.parentNode.insertBefore(box, bg.nextSibling);
        lights = [box.children[1], box.children[2]];
        return lights;
    }

    /** Resmin baskin rengi: 12x12 kopyada doygun noktalar daha agir sayilir. */
    function dominant(img) {
        var c = document.createElement('canvas');
        c.width = c.height = 12;
        var x = c.getContext('2d');
        x.drawImage(img, 0, 0, 12, 12);
        var d = x.getImageData(0, 0, 12, 12).data;
        var sum = [0, 0, 0];
        var weight = 0;
        for (var i = 0; i < d.length; i += 4) {
            var hi = Math.max(d[i], d[i + 1], d[i + 2]);
            var lo = Math.min(d[i], d[i + 1], d[i + 2]);
            var k = 1 + (hi - lo) * (hi / 255);
            sum[0] += d[i] * k;
            sum[1] += d[i + 1] * k;
            sum[2] += d[i + 2] * k;
            weight += k;
        }
        // Ortalama renk camurlu durur: doygunluk artirilir, koyu afislerin rengi de gorunecek kadar acilir.
        var mean = (sum[0] + sum[1] + sum[2]) / 3;
        var vivid = sum.map(function (v) { return Math.max(0, mean + (v - mean) * 1.9) / weight; });
        var up = 170 / Math.max(vivid[0], vivid[1], vivid[2], 20);
        return vivid.map(function (v) {
            return Math.round(Math.min(255, v * up));
        }).join(',');
    }

    function paint(rgb) {
        var l = ensureLights();
        if (!l) {
            return;
        }
        var next = l[1 - front];
        next.style.background = 'radial-gradient(ellipse at 30% 25%, rgba(' + rgb + ',.95), rgba(' + rgb + ',.28) 45%, rgba(' + rgb + ',0) 75%)';
        next.classList.add('xs-on');
        l[front].classList.remove('xs-on');
        front = 1 - front;
    }

    function cardUrl(card) {
        var el = card.querySelector('.cardImageContainer');
        var m = el && /url\(["']?(.*?)["']?\)/.exec(el.style.backgroundImage || '');
        return (m && m[1]) || (el && el.getAttribute('data-src')) || '';
    }

    function colorFrom(card) {
        var url = cardUrl(card);
        if (!url || url === lastUrl || root.classList.contains('transparentDocument')) {
            return;
        }
        lastUrl = url;
        if (colors[url]) {
            paint(colors[url]);
            return;
        }
        var img = new Image();
        img.onload = function () {
            try {
                colors[url] = dominant(img);
            } catch (e) {
                return;
            }
            if (lastUrl === url) {
                paint(colors[url]);
            }
        };
        img.src = url;
    }

    function onSelect(e) {
        if (!has('ambient') || !e.target || !e.target.closest) {
            return;
        }
        var card = e.target.closest('.card');
        if (card) {
            // Hizla gezinirken her kartta degil, durulan kartta.
            clearTimeout(colorTimer);
            colorTimer = setTimeout(colorFrom, 260, card);
        }
    }

    document.addEventListener('mouseover', onSelect);
    document.addEventListener('focusin', onSelect);
    document.addEventListener('touchstart', onSelect, { passive: true });

    // ---------- Secim listesi (kullanici ayarlari sayfasi) ----------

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

    function shot(t) {
        var box = el('span', 'xs-pick-shot');
        box.style.background = 'linear-gradient(150deg, ' + t.bg2 + ', ' + t.bg + ' 70%)';
        for (var i = 0; i < 3; i++) {
            var card = el('i');
            card.style.background = i === 1 ? 'linear-gradient(150deg, ' + t.a + ', ' + t.b + ')' : 'rgba(255,255,255,.2)';
            card.style.borderRadius = t.r + 'px';
            box.appendChild(card);
        }
        var line = el('b');
        line.style.background = t.a;
        box.appendChild(line);
        return box;
    }

    function mark(list) {
        var id = current().id;
        for (var i = 0; i < list.children.length; i++) {
            list.children[i].setAttribute('aria-pressed', String(list.children[i].getAttribute('data-tema') === id));
        }
    }

    function choose(t, list) {
        picked = t;
        try {
            localStorage.setItem(KEY, t.id);
        } catch (e) {
            // Yazilamazsa secim sayfa yenilenene dek gecerlidir.
        }
        apply();
        mark(list);
    }

    function addPicker() {
        if (!/mypreferencesmenu/i.test(location.href)) {
            return;
        }
        var page = document.querySelector('#myPreferencesMenuPage:not(.hide) .readOnlyContent');
        if (!page || page.querySelector('.xs-pick')) {
            return;
        }

        var section = el('div', 'verticalSection xs-pick');
        section.appendChild(el('h2', 'sectionTitle', 'Tema'));
        section.appendChild(el('p', 'xs-pick-note', 'Seçtiğiniz tema yalnızca bu cihazda geçerli olur.'));
        var list = el('div', 'xs-pick-list');
        THEMES.forEach(function (t) {
            var b = el('button', 'xs-pick-item');
            b.type = 'button';
            b.setAttribute('data-tema', t.id);
            b.appendChild(shot(t));
            b.appendChild(el('span', 'xs-pick-name', t.name));
            b.appendChild(el('span', 'xs-pick-desc', t.text));
            b.addEventListener('click', function () { choose(t, list); });
            list.appendChild(b);
        });
        mark(list);
        section.appendChild(list);

        var first = page.querySelector('.verticalSection');
        page.insertBefore(section, first ? first.nextSibling : null);
    }

    function route() {
        if (has('ambient') || has('aurora')) {
            ensureLights();
        }
        addPicker();
    }

    document.addEventListener('viewshow', route);
    setInterval(route, 1000);
})();
