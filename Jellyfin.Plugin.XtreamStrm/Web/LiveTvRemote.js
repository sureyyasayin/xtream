/*
 * Xtream STRM - Canli TV kumanda destegi (Jellyfin web istemcisine eklenir).
 *
 * Canli kanal izlerken:
 *   CH+ / CH-            sonraki / onceki kanal
 *   Yukari / Asagi       sonraki / onceki kanal (yalnizca alt cubuk gizliyken)
 *   Rakamlar             kanal numarasina gec
 *   Yesil                bir onceki kanala don
 *   Kirmizi / Mavi       onceki / sonraki Xtream kategorisinin ilk kanali
 *   Sol ok / Sari        kanal listesi (TV): solda kategoriler, yaninda kanallar
 *
 * Arka arkaya basildiginda yalnizca ekrandaki secim degisir; tus birakilinca son
 * secilen kanal acilir (tek baglantili hesapta her ara kanal acilip kapanmasin diye).
 * Kanal, Jellyfin'in kendi "uzaktan oynat" komutuyla acilir; istemciye dokunulmaz.
 */
(function () {
    'use strict';

    if (window.__xtreamLiveRemote) {
        return;
    }
    window.__xtreamLiveRemote = true;

    var cfg = window.__xtreamLiveRemoteCfg || { remote: true, arrows: true, libraryCard: true };

    // Sayfa https ise (or. modemin https alan adi) tarayici saglayicinin http canli yayinini engeller.
    // Sunucu bunu her zaman goremez (ters vekil X-Forwarded-Proto gondermeyebilir); "Secure" cerez
    // yalnizca https istekte gider ve canli yayin o zaman Jellyfin uzerinden verilir. Cerez her
    // tarayicida gitmeyebildigi icin oynatma bilgisi isteginin adresine de isaret eklenir.
    try {
        if (location.protocol === 'https:') {
            document.cookie = 'xtreamHttps=1; path=/; max-age=31536000; Secure; SameSite=Lax';
            markHttpsRequests();
        }
    } catch (e) {
        // Cerez ya da isaret eklenemezse eski davranis surer.
    }

    function markHttpsRequests() {
        var re = /\/(PlaybackInfo|LiveStreams\/Open)(\?|$)/i;
        var mark = function (url) {
            return re.test(url) && url.indexOf('xtreamHttps=') < 0
                ? url + (url.indexOf('?') < 0 ? '?' : '&') + 'xtreamHttps=1'
                : url;
        };

        var origFetch = window.fetch;
        if (typeof origFetch === 'function') {
            window.fetch = function (input, init) {
                if (typeof input === 'string') {
                    input = mark(input);
                } else if (typeof Request !== 'undefined' && input instanceof Request) {
                    var marked = mark(input.url);
                    if (marked !== input.url) {
                        input = new Request(marked, input);
                    }
                }
                return origFetch.call(this, input, init);
            };
        }

        var origOpen = XMLHttpRequest.prototype.open;
        XMLHttpRequest.prototype.open = function (method, url) {
            var args = Array.prototype.slice.call(arguments);
            if (typeof url === 'string') {
                args[1] = mark(url);
            }
            return origOpen.apply(this, args);
        };
    }

    // LG webOS uygulamasi kendini "uzak video oynatamaz" diye tanitir (NativeShell.AppHost.supports
    // 'remotevideo' icin false doner). Jellyfin bu yuzden Xtream (.strm / kanal) adresini oynaticiya
    // vermez, yayini /Videos/{id}/stream ile sunucu uzerinden aktarir; Jellyfin kapaninca yayin kesilir.
    // Burada 'remotevideo' destegi eklenir: oynatici saglayici adresini kendisi acar.
    // webOS uygulamasi NativeShell'i sayfa yuklendikten sonra ekledigi icin atama yakalanir.
    function enableRemoteVideo() {
        function patch(shell) {
            var host = shell && shell.AppHost;
            if (!host || typeof host.supports !== 'function' || host.supports.__xtream) {
                return;
            }
            var original = host.supports;
            var wrapped = function (command) {
                if (command && String(command).toLowerCase() === 'remotevideo') {
                    return true;
                }
                return original.apply(this, arguments);
            };
            wrapped.__xtream = true;
            host.supports = wrapped;
        }

        try {
            if (window.NativeShell) {
                patch(window.NativeShell);
                return;
            }
            var current;
            Object.defineProperty(window, 'NativeShell', {
                configurable: true,
                enumerable: true,
                get: function () { return current; },
                set: function (value) {
                    current = value;
                    patch(value);
                }
            });
        } catch (e) {
            // Tarayici izin vermezse eski davranis surer.
        }
    }

    if (cfg.remoteVideo !== false) {
        enableRemoteVideo();
    }

    var ZAP_DELAY = 650;
    var DIGIT_DELAY = 1600;
    var CHANNEL_CACHE_MS = 10 * 60 * 1000;
    var SESSION_MAX_AGE = 15000;

    var channels = null;
    var channelsAt = 0;
    var channelsLoading = null;

    // Xtream kategorileri ve numara araliklari: [{Name, First, Last}]
    var categories = [];
    var categoriesLoading = Promise.resolve();

    var session = { id: null, itemId: null, isLive: false, at: 0, number: NaN };
    var refreshing = null;
    var previousId = null;

    var pending = -1;
    var zapTimer = null;
    var digits = '';
    var digitTimer = null;

    var overlay = null;
    var overlayTimer = null;
    var lastHref = '';
    var lastVideo = false;
    var routeTimers = [];

    function api() {
        return window.ApiClient;
    }

    function onVideoPage() {
        var re = /\/video(\?|$)/;
        return re.test(location.hash || '') || re.test(location.pathname || '');
    }

    function getJson(path, query) {
        var a = api();
        return a.ajax({ type: 'GET', url: a.getUrl(path, query), dataType: 'json' });
    }

    // "Xtream Canli TV" klasor gorunumu (Jellyfin kanali): oradan acilan kanallar da canli sayilir.
    var folderChannelId = null;
    var folderLookup = null;

    // "Xtream Filmler" / "Xtream Diziler" kutulari: ogeye tiklaninca kutuphanedeki kart acilir.
    var catalogChannelIds = {};

    function loadFolderChannelId() {
        if (folderLookup) {
            return folderLookup;
        }

        folderLookup = getJson('Channels', { UserId: api().getCurrentUserId() }).then(function (r) {
            ((r && r.Items) || []).forEach(function (c) {
                if (c.Name === 'Xtream Canlı TV') {
                    folderChannelId = c.Id;
                } else if (c.Name === 'Xtream Filmler' || c.Name === 'Xtream Diziler') {
                    catalogChannelIds[c.Id] = true;
                }
            });
            return folderChannelId;
        }, function () {
            folderLookup = null;
            return null;
        });
        return folderLookup;
    }

    function isFolderItem(item) {
        return !!item && !!folderChannelId && item.ChannelId === folderChannelId;
    }

    function isLiveItem(item) {
        return !!item && (item.Type === 'TvChannel' || item.Type === 'LiveTvChannel' || (item.Type === 'Program' && !!item.ChannelId) || isFolderItem(item));
    }

    /** Klasor gorunumundeki adlar "101 · KANAL" bicimindedir. */
    function numberFromName(name) {
        var m = /^(\d+) · /.exec(name || '');
        return m ? parseInt(m[1], 10) : NaN;
    }

    function refreshSession() {
        var a = api();
        if (!a || typeof a.deviceId !== 'function') {
            return Promise.resolve(session);
        }

        if (refreshing) {
            return refreshing;
        }

        refreshing = loadFolderChannelId().then(function () {
            return getJson('Sessions', { deviceId: a.deviceId() });
        }).then(function (list) {
            var s = null;
            (list || []).forEach(function (x) {
                if (!s || (x.NowPlayingItem && !s.NowPlayingItem)) {
                    s = x;
                }
            });

            var item = s && s.NowPlayingItem;
            session.id = s ? s.Id : null;
            session.isLive = isLiveItem(item);
            session.itemId = session.isLive ? (item.Type === 'Program' ? item.ChannelId : item.Id) : null;
            session.number = isFolderItem(item) ? numberFromName(item.Name) : NaN;
            session.at = Date.now();
            refreshing = null;
            return session;
        }, function () {
            refreshing = null;
            return session;
        });

        return refreshing;
    }

    function channelNumber(c) {
        var n = parseFloat(c.ChannelNumber);
        return isNaN(n) ? Infinity : n;
    }

    function compareChannels(x, y) {
        var a = channelNumber(x);
        var b = channelNumber(y);
        if (a !== b) {
            return a < b ? -1 : 1;
        }

        return String(x.SortName || x.Name || '').localeCompare(String(y.SortName || y.Name || ''));
    }

    function loadChannels() {
        if (channels && Date.now() - channelsAt < CHANNEL_CACHE_MS) {
            return Promise.resolve(channels);
        }

        if (channelsLoading) {
            return channelsLoading;
        }

        var a = api();
        channelsLoading = getJson('LiveTv/Channels', {
            UserId: a.getCurrentUserId(),
            EnableImages: true,
            EnableImageTypes: 'Primary',
            ImageTypeLimit: 1,
            EnableUserData: false,
            AddCurrentProgram: false
        }).then(function (r) {
            var items = ((r && r.Items) || []).slice();
            items.sort(compareChannels);
            channels = items;
            channelsAt = Date.now();
            channelsLoading = null;

            // Kategoriler istege bagli: alinamazsa yalnizca kategori ozellikleri calismaz.
            categoriesLoading = getJson('XtreamStrm/LiveCategories').then(function (c) {
                categories = Array.isArray(c) ? c : [];
            }, function () { });
            return channels;
        }, function (err) {
            channelsLoading = null;
            throw err;
        });

        return channelsLoading;
    }

    function indexOfChannel(list, id) {
        for (var i = 0; i < list.length; i++) {
            if (list[i].Id === id) {
                return i;
            }
        }

        return -1;
    }

    function findByNumber(list, text) {
        var want = parseFloat(text);
        for (var i = 0; i < list.length; i++) {
            if (String(list[i].ChannelNumber) === text || parseFloat(list[i].ChannelNumber) === want) {
                return list[i];
            }
        }

        return null;
    }

    function categoryIndex(number) {
        for (var i = 0; i < categories.length; i++) {
            if (number >= categories[i].First && number <= categories[i].Last) {
                return i;
            }
        }

        return -1;
    }

    function label(ch) {
        return (ch.ChannelNumber ? ch.ChannelNumber + '   ' : '') + (ch.Name || '');
    }

    function show(ch) {
        var ci = categoryIndex(channelNumber(ch));
        showText(label(ch), false, ci >= 0 ? categories[ci].Name : '');
    }

    function showText(text, sticky, sub) {
        if (!overlay || !document.body.contains(overlay)) {
            overlay = document.createElement('div');
            overlay.setAttribute('aria-live', 'polite');
            overlay.style.cssText = [
                'position:fixed', 'top:6%', 'right:4%', 'z-index:2147483647',
                'padding:.5em 1em', 'border-radius:.35em', 'background:rgba(0,0,0,.8)',
                'color:#fff', 'font-size:2.4em', 'font-weight:600', 'line-height:1.3',
                'max-width:60%', 'white-space:nowrap', 'overflow:hidden', 'text-overflow:ellipsis',
                'pointer-events:none', 'opacity:0', 'transition:opacity .2s'
            ].join(';');
            document.body.appendChild(overlay);
        }

        overlay.textContent = '';
        if (sub) {
            var small = document.createElement('div');
            small.style.cssText = 'font-size:.5em;font-weight:500;opacity:.75;overflow:hidden;text-overflow:ellipsis';
            small.textContent = sub;
            overlay.appendChild(small);
        }

        var main = document.createElement('div');
        main.style.cssText = 'overflow:hidden;text-overflow:ellipsis';
        main.textContent = text;
        overlay.appendChild(main);
        overlay.style.opacity = '1';
        clearTimeout(overlayTimer);
        if (!sticky) {
            overlayTimer = setTimeout(function () {
                overlay.style.opacity = '0';
            }, 2500);
        }
    }

    function playChannel(ch) {
        if (!ch || ch.Id === session.itemId) {
            return;
        }

        var start = session.id ? Promise.resolve(session) : refreshSession();
        start.then(function (s) {
            if (!s.id) {
                showText('Kanal değiştirilemedi');
                return;
            }

            var cur = channels ? currentIndex(channels) : -1;
            previousId = cur >= 0 ? channels[cur].Id : s.itemId;
            s.itemId = ch.Id;
            s.number = NaN;
            var a = api();
            a.ajax({
                type: 'POST',
                url: a.getUrl('Sessions/' + s.id + '/Playing', { playCommand: 'PlayNow', itemIds: ch.Id })
            }).then(null, function () {
                showText('Kanal açılamadı: ' + (ch.Name || ''));
            });

            // Yeni kanal oynamaya basladiktan sonra durumu dogrula.
            setTimeout(refreshSession, 5000);
        });
    }

    /** Secimi gosterir; tuslar birakilinca (ZAP_DELAY) secili kanal acilir. */
    function moveTo(list, idx) {
        pending = idx;
        show(list[idx]);
        clearTimeout(zapTimer);
        zapTimer = setTimeout(function () {
            var i = pending;
            pending = -1;
            if (i >= 0 && channels && channels[i]) {
                playChannel(channels[i]);
            }
        }, ZAP_DELAY);
    }

    function currentIndex(list) {
        if (pending >= 0) {
            return pending;
        }

        var i = indexOfChannel(list, session.itemId);
        if (i < 0 && !isNaN(session.number)) {
            // Klasor gorunumunden acilmis: Canli TV'deki ayni numarali kanal.
            for (var j = 0; j < list.length; j++) {
                if (channelNumber(list[j]) === session.number) {
                    return j;
                }
            }
        }

        return i;
    }

    function zap(dir) {
        loadChannels().then(function (list) {
            if (!list.length) {
                return;
            }

            var base = currentIndex(list);
            if (base < 0) {
                base = dir > 0 ? -1 : 0;
            }

            moveTo(list, (base + dir + list.length) % list.length);
        }, function () {
            showText('Kanal listesi alınamadı');
        });
    }

    function jumpCategory(dir) {
        loadChannels().then(function (list) {
            if (!list.length || !categories.length) {
                return;
            }

            var base = currentIndex(list);
            var ci = base >= 0 ? categoryIndex(channelNumber(list[base])) : -1;
            var n = categories.length;
            for (var step = 1; step <= n; step++) {
                var target = ci < 0 ? (dir > 0 ? step - 1 : n - step) : (ci + dir * step + n * step) % n;
                var cat = categories[target];
                for (var i = 0; i < list.length; i++) {
                    var num = channelNumber(list[i]);
                    if (num >= cat.First && num <= cat.Last) {
                        moveTo(list, i);
                        return;
                    }
                }
            }
        });
    }

    function digit(d) {
        clearTimeout(zapTimer);
        pending = -1;
        digits = (digits + d).slice(-4);
        var typed = digits;
        showText(typed + ' _', true);

        loadChannels().then(function (list) {
            if (digits !== typed) {
                return;
            }

            var ch = findByNumber(list, typed);
            showText(ch ? label(ch) : typed + ' _', true);
        });

        clearTimeout(digitTimer);
        digitTimer = setTimeout(function () {
            var want = digits;
            digits = '';
            loadChannels().then(function (list) {
                var ch = findByNumber(list, want);
                if (ch) {
                    show(ch);
                    playChannel(ch);
                } else {
                    showText(want + ': kanal yok');
                }
            });
        }, DIGIT_DELAY);
    }

    function goPrevious() {
        if (!previousId) {
            return;
        }

        loadChannels().then(function (list) {
            var i = indexOfChannel(list, previousId);
            if (i >= 0) {
                show(list[i]);
                playChannel(list[i]);
            }
        });
    }

    function keyName(e) {
        switch (e.keyCode) {
            case 33:
            case 427:
                return 'chup';
            case 34:
            case 428:
                return 'chdown';
            case 38:
                return 'up';
            case 40:
                return 'down';
            case 403:
                return 'red';
            case 404:
                return 'green';
            case 406:
                return 'blue';
            default:
                break;
        }

        if (e.key === 'ChannelUp') {
            return 'chup';
        }

        if (e.key === 'ChannelDown') {
            return 'chdown';
        }

        if (e.keyCode >= 48 && e.keyCode <= 57) {
            return 'd' + (e.keyCode - 48);
        }

        if (e.keyCode >= 96 && e.keyCode <= 105) {
            return 'd' + (e.keyCode - 96);
        }

        return null;
    }

    function osdVisible() {
        var els = document.querySelectorAll('.videoOsdBottom');
        for (var i = 0; i < els.length; i++) {
            var el = els[i];
            if (el.offsetParent !== null && !el.classList.contains('videoOsdBottom-hidden') && !el.classList.contains('hide')) {
                return true;
            }
        }

        return false;
    }

    function dialogOpen() {
        // Jellyfin her acik pencere icin bir .dialogContainer olusturur, kapaninca kaldirir.
        return !!document.querySelector('.dialogContainer');
    }

    function handle(k) {
        if (k === 'chup' || k === 'up') {
            zap(1);
        } else if (k === 'chdown' || k === 'down') {
            zap(-1);
        } else if (k === 'green') {
            goPrevious();
        } else if (k === 'red') {
            jumpCategory(-1);
        } else if (k === 'blue') {
            jumpCategory(1);
        } else if (k.charAt(0) === 'd') {
            digit(k.charAt(1));
        }
    }

    function consume(e) {
        e.preventDefault();
        e.stopPropagation();
        if (e.stopImmediatePropagation) {
            e.stopImmediatePropagation();
        }
    }

    /* ------------------------------------------------------------------------------------------
     * Kanal listesi: canli kanal izlerken ekranin solunda acilir. Solda Xtream kategorileri,
     * yaninda secili kategorinin kanallari; kanala basinca (OK ya da tiklama) o kanal acilir.
     *
     * Acma   : Sol ok (alt cubuk gizliyken), Sari tus ya da isaretciyle sol kenardaki dugme
     * Gezinme: oklar; CH+ / CH- sayfa sayfa; Kirmizi / Mavi onceki / sonraki kategori
     * Kapama : Geri, Sari tus, bos alana tiklama; dokunulmazsa LIST_IDLE sonra kendisi
     *
     * Simdilik yalnizca TV'de (LG webOS ya da Jellyfin'in TV gorunumu). Liste ve yayin bilgisi
     * Jellyfin'den gelir, saglayiciya istek gitmez. Yalnizca gorunen satirlar cizilir.
     * ---------------------------------------------------------------------------------------- */
    var LIST_IDLE = 30000;
    var GUIDE_CACHE_MS = 3 * 60 * 1000;

    var list = null;
    var listOpen = false;
    var listColumn = 'cats';
    var listGroups = [];
    var listIdleTimer = null;
    var listFillTimer = null;
    var listGuideTimer = null;
    var listEdge = null;
    var listEdgeTimer = null;
    var listPointer = { x: -1, y: -1 };
    var swallowKeyUp = {};

    // Kanal kimligi -> { name, start, end }; guideAt: grubun en son soruldugu an.
    var guide = {};

    var LIST_CSS = [
        '.xsl{position:fixed;top:0;right:0;bottom:0;left:0;z-index:2147483646;visibility:hidden;',
        'color:#fff;font-size:2.5vh;line-height:1.25;cursor:default;-webkit-user-select:none;user-select:none;',
        'transition:visibility 0s linear .22s}',
        '.xsl.xsl-open{visibility:visible;transition-delay:0s}',
        '.xsl *{box-sizing:border-box}',
        '.xsl-panel{position:absolute;top:0;bottom:0;left:0;width:104vh;max-width:100%;display:flex;',
        'opacity:0;transform:translateX(-6vh);transition:transform .22s ease-out,opacity .22s ease-out;',
        'box-shadow:0 0 8vh rgba(0,0,0,.7)}',
        '.xsl-open .xsl-panel{opacity:1;transform:none}',
        '.xsl-col{display:flex;flex-direction:column;min-width:0;height:100%}',
        '.xsl-cats{width:40vh;flex:none;background:rgba(10,12,16,.96)}',
        '.xsl-chans{flex:1 1 0;background:rgba(21,24,31,.93)}',
        '.xsl-head{flex:none;height:11vh;padding:4vh 3vh 0;display:flex;align-items:baseline}',
        '.xsl-title{flex:1 1 0;min-width:0;font-size:3.2vh;font-weight:600}',
        '.xsl-clock{flex:none;margin-left:2vh;font-size:2.6vh;opacity:.75}',
        '.xsl-view{position:relative;flex:1 1 0;min-height:0;overflow:hidden}',
        '.xsl-track{position:absolute;top:0;left:0;right:0;transition:transform .13s ease-out}',
        '.xsl-jump{transition:none}',
        '.xsl-row{position:absolute;left:1.2vh;right:1.2vh;display:flex;align-items:center;',
        'border-radius:.9vh;padding:0 1.8vh}',
        '.xsl-cut{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}',
        '.xsl-name{flex:1 1 0;min-width:0}',
        '.xsl-count{flex:none;margin-left:1.4vh;font-size:2vh;opacity:.55}',
        '.xsl-sel{background:rgba(255,255,255,.13)}',
        '.xsl-active .xsl-sel{background:#00a4dc}',
        '.xsl-active .xsl-sel .xsl-count,.xsl-active .xsl-sel .xsl-info,.xsl-active .xsl-sel .xsl-no{opacity:.95}',
        '.xsl-logo{flex:none;width:9.6vh;height:6vh;margin-right:1.8vh;display:flex;align-items:center;',
        'justify-content:center;border-radius:.6vh;background:rgba(255,255,255,.09);overflow:hidden}',
        '.xsl-logo img{max-width:88%;max-height:86%;display:block}',
        '.xsl-no{font-size:2.1vh;opacity:.6}',
        '.xsl-text{flex:1 1 0;min-width:0}',
        '.xsl-line{display:flex;align-items:baseline}',
        '.xsl-line .xsl-no{flex:none;margin-right:1.2vh}',
        '.xsl-info{font-size:2vh;opacity:.65;margin-top:.2vh}',
        '.xsl-bar{height:.35vh;margin-top:.6vh;border-radius:.2vh;background:rgba(255,255,255,.2);overflow:hidden}',
        '.xsl-bar div{height:100%;background:#00a4dc}',
        '.xsl-active .xsl-sel .xsl-bar div{background:#fff}',
        '.xsl-now{flex:none;margin-left:1.4vh;font-size:1.8vh;font-weight:600;color:#4cc9f5}',
        '.xsl-active .xsl-sel .xsl-now{color:#fff}',
        '.xsl-here .xsl-name{color:#4cc9f5;font-weight:600}',
        '.xsl-active .xsl-sel.xsl-here .xsl-name{color:#fff}',
        '.xsl-foot{flex:none;height:6.5vh;padding:0 3vh;display:flex;align-items:center;font-size:1.9vh;opacity:.6}',
        '.xsl-empty{padding:3vh;opacity:.7}',
        '.xsl-edge{position:fixed;left:0;top:50%;z-index:2147483645;transform:translate(-100%,-50%);',
        'padding:2.4vh 2.2vh;border-radius:0 1.2vh 1.2vh 0;background:rgba(10,12,16,.9);color:#fff;',
        'font-size:2.5vh;font-weight:600;cursor:pointer;transition:transform .2s ease-out}',
        '.xsl-edge.xsl-edge-on{transform:translate(0,-50%)}'
    ].join('');

    function tvLayout() {
        return /Web0S|webOS|Tizen|SMART-TV|SmartTV/i.test(navigator.userAgent)
            || document.documentElement.classList.contains('layout-tv');
    }

    function listEnabled() {
        return cfg.list !== false && tvLayout();
    }

    function el(cls, parent, text) {
        var d = document.createElement('div');
        d.className = cls;
        if (text !== undefined) {
            d.textContent = text;
        }
        if (parent) {
            parent.appendChild(d);
        }
        return d;
    }

    function addListCss() {
        if (!document.getElementById('xslStyle')) {
            var st = document.createElement('style');
            st.id = 'xslStyle';
            st.textContent = LIST_CSS;
            document.head.appendChild(st);
        }
    }

    function pad2(n) {
        return (n < 10 ? '0' : '') + n;
    }

    function clock(ms) {
        var d = new Date(ms);
        return pad2(d.getHours()) + ':' + pad2(d.getMinutes());
    }

    /**
     * Tek sutunluk liste. Binlerce satirda da TV yavaslamasin diye yalnizca gorunen satirlar
     * (ve birkac komsusu) sayfada durur.
     */
    function makeColumn(view, rowVh, fill) {
        var track = el('xsl-track', view);
        var rows = {};
        var c = { items: [], focus: 0, top: 0 };

        function rowHeight() {
            return Math.max(24, Math.round(window.innerHeight * rowVh / 100));
        }

        function maxTop() {
            return Math.max(0, c.items.length * rowHeight() - view.clientHeight);
        }

        function paint(jump) {
            var h = rowHeight();
            c.top = Math.max(0, Math.min(maxTop(), c.top));
            var first = Math.max(0, Math.floor(c.top / h) - 3);
            var last = Math.min(c.items.length - 1, Math.ceil((c.top + view.clientHeight) / h) + 3);
            Object.keys(rows).forEach(function (k) {
                if (k < first || k > last) {
                    track.removeChild(rows[k]);
                    delete rows[k];
                }
            });
            for (var i = first; i <= last; i++) {
                if (!rows[i]) {
                    rows[i] = el('xsl-row', track);
                    rows[i].style.top = (i * h) + 'px';
                    rows[i].style.height = (h - Math.round(h * .06)) + 'px';
                    fill(rows[i], c.items[i]);
                }
                rows[i].classList.toggle('xsl-sel', i === c.focus);
            }
            track.classList.toggle('xsl-jump', !!jump);
            track.style.transform = 'translateY(' + (-c.top) + 'px)';
        }

        c.set = function (items, focus) {
            track.textContent = '';
            rows = {};
            c.items = items;
            c.focus = Math.max(0, Math.min(items.length - 1, focus || 0));
            // Secili satir ortaya yakin dursun: ustundeki ve altindaki kanallar da gorunsun.
            c.top = c.focus * rowHeight() - (view.clientHeight - rowHeight()) / 2;
            paint(true);
        };

        c.move = function (to) {
            var h = rowHeight();
            var far = Math.abs(to - c.focus) > 12;
            c.focus = to;
            c.top = Math.min(c.top, Math.max(0, (to - 1) * h));
            c.top = Math.max(c.top, (to + 2) * h - view.clientHeight);
            paint(far);
        };

        c.scroll = function (count) {
            c.top += count * rowHeight();
            paint(false);
        };

        c.refill = function () {
            Object.keys(rows).forEach(function (k) {
                rows[k].textContent = '';
                rows[k].classList.remove('xsl-here');
                fill(rows[k], c.items[k]);
            });
        };

        c.page = function () {
            return Math.max(1, Math.floor(view.clientHeight / rowHeight()) - 1);
        };

        c.at = function (clientY) {
            var y = clientY - view.getBoundingClientRect().top;
            var i = y < 0 || y >= view.clientHeight ? -1 : Math.floor((y + c.top) / rowHeight());
            return i >= 0 && i < c.items.length ? i : -1;
        };

        return c;
    }

    /** Kanallari Xtream kategorilerine ayirir; numara araligi disinda kalanlar "Diger" altinda. */
    function buildGroups(all) {
        var groups = categories.map(function (c) {
            return { name: c.Name, first: c.First, last: c.Last, channels: [], guideAt: 0 };
        });
        var rest = { name: groups.length ? 'Diğer' : 'Tüm kanallar', channels: [], guideAt: 0 };
        all.forEach(function (ch) {
            var i = categoryIndex(channelNumber(ch));
            (i >= 0 ? groups[i] : rest).channels.push(ch);
        });
        groups.push(rest);
        return groups.filter(function (g) { return g.channels.length; });
    }

    function playingId() {
        var i = channels ? currentIndex(channels) : -1;
        return i >= 0 ? channels[i].Id : null;
    }

    function fillCategory(row, g) {
        el('xsl-name xsl-cut', row, g.name);
        el('xsl-count', row, String(g.channels.length));
        if (indexOfChannel(g.channels, list.playing) >= 0) {
            row.classList.add('xsl-here');
        }
    }

    function fillChannel(row, ch) {
        var number = ch.ChannelNumber || '';
        var logo = el('xsl-logo', row);
        var tag = ch.ImageTags && ch.ImageTags.Primary;
        if (tag) {
            var img = document.createElement('img');
            img.alt = '';
            img.onerror = function () {
                if (img.parentNode) {
                    img.parentNode.removeChild(img);
                }
            };
            img.src = api().getUrl('Items/' + ch.Id + '/Images/Primary', { maxHeight: 120, quality: 90, tag: tag });
            logo.appendChild(img);
        }

        var text = el('xsl-text', row);
        var line = el('xsl-line', text);
        el('xsl-no', line, number);
        el('xsl-name xsl-cut', line, ch.Name || '');

        var now = Date.now();
        var p = guide[ch.Id];
        if (p && p.start <= now && p.end > now) {
            el('xsl-info xsl-cut', text, clock(p.start) + '–' + clock(p.end) + '  ' + p.name);
            var bar = el('', el('xsl-bar', text));
            bar.style.width = Math.round((now - p.start) * 100 / (p.end - p.start)) + '%';
        }

        if (ch.Id === list.playing) {
            row.classList.add('xsl-here');
            el('xsl-now', row, 'İzleniyor');
        }
    }

    /** Gruptaki kanallarda su an oynayan programlar (Jellyfin'in rehberinden). */
    function loadGuide(g) {
        if (Date.now() - g.guideAt < GUIDE_CACHE_MS) {
            return;
        }

        g.guideAt = Date.now();
        for (var i = 0; i < g.channels.length; i += 50) {
            getJson('LiveTv/Programs', {
                UserId: api().getCurrentUserId(),
                ChannelIds: g.channels.slice(i, i + 50).map(function (c) { return c.Id; }).join(','),
                IsAiring: true,
                EnableImages: false,
                EnableUserData: false,
                EnableTotalRecordCount: false
            }).then(function (r) {
                ((r && r.Items) || []).forEach(function (p) {
                    guide[p.ChannelId] = { name: p.Name || '', start: Date.parse(p.StartDate), end: Date.parse(p.EndDate) };
                });
                if (listOpen && list.group === g) {
                    list.chans.refill();
                }
            }, function () {
                g.guideAt = 0;
            });
        }
    }

    function showGroup(g) {
        list.group = g;
        list.chanTitle.textContent = g ? g.name : '';
        var i = g ? indexOfChannel(g.channels, list.playing) : -1;
        list.chans.set(g ? g.channels : [], i);
        clearTimeout(listGuideTimer);
        if (g) {
            // Kategoriler arasinda hizla gezerken her biri icin rehber sorulmasin.
            listGuideTimer = setTimeout(function () { loadGuide(g); }, 250);
        }
    }

    function setColumn(name) {
        // Secimi bekleyen kategori varsa kanallarina gecmeden once yuklensin.
        if (name === 'chans') {
            clearTimeout(listFillTimer);
            if (list.group !== list.cats.items[list.cats.focus]) {
                showGroup(list.cats.items[list.cats.focus]);
            }
            if (!list.chans.items.length) {
                return;
            }
        }

        listColumn = name;
        list.catsEl.classList.toggle('xsl-active', name === 'cats');
        list.chansEl.classList.toggle('xsl-active', name === 'chans');
        list.foot.textContent = name === 'cats' ? 'OK: kanalları göster  ·  Geri: kapat' : 'OK: kanalı aç  ·  Sol: kategoriler  ·  Geri: kapat';
    }

    function focusCategory(i) {
        list.cats.move(i);
        clearTimeout(listFillTimer);
        listFillTimer = setTimeout(function () { showGroup(list.cats.items[i]); }, 80);
    }

    function pickChannel(i) {
        var ch = list.chans.items[i];
        if (!ch) {
            return;
        }

        closeList();
        show(ch);
        if (ch.Id !== list.playing) {
            playChannel(ch);
        }
    }

    function touchList() {
        clearTimeout(listIdleTimer);
        listIdleTimer = setTimeout(closeList, LIST_IDLE);
    }

    function buildList() {
        addListCss();
        var root = el('xsl');
        root.setAttribute('role', 'dialog');
        root.setAttribute('aria-label', 'Kanal listesi');
        var panel = el('xsl-panel', root);

        var catsEl = el('xsl-col xsl-cats', panel);
        el('xsl-title', el('xsl-head', catsEl), 'Kategoriler');
        var catsView = el('xsl-view', catsEl);

        var chansEl = el('xsl-col xsl-chans', panel);
        var head = el('xsl-head', chansEl);
        var chanTitle = el('xsl-title xsl-cut', head);
        var clockEl = el('xsl-clock', head);
        var chansView = el('xsl-view', chansEl);
        var foot = el('xsl-foot', chansEl);

        list = {
            root: root, catsEl: catsEl, chansEl: chansEl, chanTitle: chanTitle, clock: clockEl, foot: foot,
            cats: makeColumn(catsView, 7, fillCategory),
            chans: makeColumn(chansView, 10, fillChannel),
            group: null, playing: null
        };

        // Isaretci (LG sihirli kumanda) olaylari Jellyfin'e gecmesin: tiklama yayini duraklatiyor.
        ['click', 'dblclick', 'mousedown', 'mouseup', 'pointerdown', 'pointerup', 'mousemove', 'pointermove', 'contextmenu'].forEach(function (t) {
            root.addEventListener(t, function (e) { e.stopPropagation(); });
        });

        root.addEventListener('click', function (e) {
            touchList();
            if (!panel.contains(e.target)) {
                closeList();
            } else if (catsView.contains(e.target)) {
                var g = list.cats.at(e.clientY);
                if (g >= 0) {
                    list.cats.move(g);
                    setColumn('chans');
                }
            } else if (chansView.contains(e.target)) {
                var i = list.chans.at(e.clientY);
                if (i >= 0) {
                    pickChannel(i);
                }
            }
        });

        // Kategori isaretci uzerinden gecince degismez (kanallara giderken baska kategoriye kaymasin).
        chansView.addEventListener('mousemove', function (e) {
            if (e.clientX === listPointer.x && e.clientY === listPointer.y) {
                return;
            }
            listPointer = { x: e.clientX, y: e.clientY };
            touchList();
            var i = list.chans.at(e.clientY);
            if (i >= 0 && (i !== list.chans.focus || listColumn !== 'chans')) {
                setColumn('chans');
                list.chans.focus = i;
                list.chans.scroll(0);
            }
        });

        root.addEventListener('wheel', function (e) {
            e.preventDefault();
            e.stopPropagation();
            touchList();
            (catsEl.contains(e.target) ? list.cats : list.chans).scroll(e.deltaY > 0 ? 2 : -2);
        }, { passive: false });
    }

    function openList() {
        if (listOpen) {
            return;
        }

        if (!list) {
            buildList();
        }
        if (!document.body.contains(list.root)) {
            document.body.appendChild(list.root);
        }

        listOpen = true;
        hideEdge();
        touchList();
        list.clock.textContent = clock(Date.now());
        // Tarayici kapali durumu bir kez cizsin ki acilis kayarak gelsin.
        void list.root.offsetWidth;
        list.root.classList.add('xsl-open');

        loadChannels().then(function (all) {
            return categoriesLoading.then(function () { return all; });
        }).then(function (all) {
            if (!listOpen) {
                return;
            }

            if (list.source !== all || list.sourceCats !== categories) {
                listGroups = buildGroups(all);
                list.source = all;
                list.sourceCats = categories;
            }
            list.playing = playingId();
            var current = 0;
            listGroups.forEach(function (g, i) {
                if (indexOfChannel(g.channels, list.playing) >= 0) {
                    current = i;
                }
            });
            list.cats.set(listGroups, current);
            showGroup(listGroups[current]);
            setColumn('cats');
        }, function () {
            closeList();
            showText('Kanal listesi alınamadı');
        });
    }

    function closeList() {
        clearTimeout(listIdleTimer);
        clearTimeout(listFillTimer);
        clearTimeout(listGuideTimer);
        if (listOpen) {
            listOpen = false;
            list.root.classList.remove('xsl-open');
        }
    }

    function listKeyName(e) {
        switch (e.keyCode) {
            case 13: return 'ok';
            case 37: return 'left';
            case 39: return 'right';
            case 405: return 'yellow';
            // Geri: LG webOS 461, Tizen 10009, klavye Esc / Geri silme
            case 461:
            case 10009:
            case 27:
            case 8: return 'back';
            default: return keyName(e);
        }
    }

    /** Liste acikken tuslar; true = tus kullanildi (Jellyfin'e gecmez). */
    function listKey(k, repeat) {
        var inCats = listColumn === 'cats';
        var col = inCats ? list.cats : list.chans;
        var n = col.items.length;
        var go = inCats ? focusCategory : col.move;
        touchList();

        if (k === 'back' || k === 'yellow') {
            closeList();
        } else if (k.charAt(0) === 'd' && k.length === 2) {
            closeList();
            if (cfg.remote !== false) {
                handle(k);
            }
        } else if (!n) {
            return true;
        } else if (k === 'up' || k === 'down') {
            var to = col.focus + (k === 'down' ? 1 : -1);
            // Basa / sona sarma yalnizca yeni basista; tus basili tutulunca ucta durur.
            if (to < 0 || to >= n) {
                to = repeat ? col.focus : (to + n) % n;
            }
            go(to);
        } else if (k === 'chup' || k === 'chdown') {
            go(Math.max(0, Math.min(n - 1, col.focus + (k === 'chdown' ? 1 : -1) * col.page())));
        } else if (k === 'red' || k === 'blue') {
            var cats = list.cats.items.length;
            list.cats.move((list.cats.focus + (k === 'blue' ? 1 : -1) + cats) % cats);
            showGroup(list.cats.items[list.cats.focus]);
        } else if (k === 'left') {
            if (!inCats) {
                setColumn('cats');
            }
        } else if (k === 'right') {
            setColumn('chans');
        } else if (k === 'ok') {
            if (inCats) {
                setColumn('chans');
            } else if (!repeat) {
                pickChannel(col.focus);
            }
        }
        return true;
    }

    function consumeKey(e) {
        swallowKeyUp[e.keyCode] = true;
        consume(e);
    }

    /** Kanal listesinin tuslari; true = tus kullanildi. */
    function onListKey(e) {
        if (!listEnabled() || e.ctrlKey || e.altKey || e.metaKey || e.shiftKey) {
            return false;
        }

        var k = listKeyName(e);
        if (!k) {
            return false;
        }

        if (listOpen) {
            consumeKey(e);
            listKey(k, e.repeat);
            return true;
        }

        if ((k !== 'left' && k !== 'yellow') || !api() || !onVideoPage() || dialogOpen()) {
            return false;
        }

        // Sol ok alt cubuk acikken cubuktaki dugmeler arasinda gezinir.
        if (!session.isLive || (k === 'left' && osdVisible())) {
            return false;
        }

        consumeKey(e);
        if (!e.repeat) {
            openList();
        }
        return true;
    }

    function onKeyUp(e) {
        if (swallowKeyUp[e.keyCode]) {
            delete swallowKeyUp[e.keyCode];
            consume(e);
        }
    }

    function hideEdge() {
        clearTimeout(listEdgeTimer);
        if (listEdge) {
            listEdge.classList.remove('xsl-edge-on');
        }
    }

    /** Isaretci oynayinca sol kenarda "Kanallar" dugmesi belirir. */
    function onPointer(e) {
        if (listOpen || !session.isLive || !listEnabled() || !onVideoPage() || dialogOpen()) {
            return;
        }

        if (e.clientX === listPointer.x && e.clientY === listPointer.y) {
            return;
        }
        listPointer = { x: e.clientX, y: e.clientY };

        if (!listEdge) {
            addListCss();
            listEdge = el('xsl-edge', null, 'Kanallar ›');
            ['mousedown', 'mouseup', 'pointerdown', 'pointerup', 'dblclick'].forEach(function (t) {
                listEdge.addEventListener(t, function (ev) { ev.stopPropagation(); });
            });
            listEdge.addEventListener('click', function (ev) {
                consume(ev);
                openList();
            });
        }
        if (!document.body.contains(listEdge)) {
            document.body.appendChild(listEdge);
            void listEdge.offsetWidth;
        }
        listEdge.classList.add('xsl-edge-on');
        clearTimeout(listEdgeTimer);
        listEdgeTimer = setTimeout(hideEdge, 3500);
    }

    function onKey(e) {
        if (onListKey(e)) {
            return;
        }

        if (cfg.remote === false || e.ctrlKey || e.altKey || e.metaKey || e.shiftKey) {
            return;
        }

        var k = keyName(e);
        if (!k || !api() || !onVideoPage() || dialogOpen()) {
            return;
        }

        var isArrow = k === 'up' || k === 'down';
        if (isArrow && (!cfg.arrows || osdVisible())) {
            return;
        }

        // Donulecek kanal yokken Yesil tus Jellyfin'e kalir.
        if (k === 'green' && !previousId) {
            return;
        }

        // Kategori bilgisi yoksa Kirmizi / Mavi Jellyfin'e kalir.
        if ((k === 'red' || k === 'blue') && !categories.length) {
            return;
        }

        if (session.isLive && Date.now() - session.at < 60000) {
            consume(e);
            handle(k);
            return;
        }

        // Durum bilinmiyor: kanal tuslari baska bir ise yaramadigi icin sorup devam et.
        if (k === 'chup' || k === 'chdown') {
            consume(e);
            refreshSession().then(function (s) {
                if (s.isLive) {
                    handle(k);
                }
            });
        }
    }

    /**
     * Xtream Filmler / Diziler kutusundan bir film, dizi, sezon ya da bolum sayfasi acildiysa
     * kutuphanedeki karsiliginin kartina gecer (afis, ozet, izlenme durumu kutuphanedeki gibi).
     */
    var redirecting = {};

    function openLibraryCard() {
        var m = /[#/](details|list)\?(.*)$/.exec(location.hash || '');
        if (!m || !api() || cfg.libraryCard === false) {
            return;
        }

        var params = {};
        m[2].split('&').forEach(function (kv) {
            var i = kv.indexOf('=');
            if (i > 0) {
                params[kv.slice(0, i)] = decodeURIComponent(kv.slice(i + 1));
            }
        });

        var id = m[1] === 'details' ? params.id : params.parentId;
        if (!id || redirecting[id]) {
            return;
        }

        redirecting[id] = true;
        var a = api();
        loadFolderChannelId().then(function () {
            return getJson('Users/' + a.getCurrentUserId() + '/Items/' + id);
        }).then(function (item) {
            if (!item || !catalogChannelIds[item.ChannelId]) {
                return null;
            }

            return getJson('XtreamStrm/LibraryItem/' + id);
        }).then(function (r) {
            var target = r && r.id;
            // Kullanici bu arada baska sayfaya gectiyse yonlendirme yapilmaz.
            if (target && location.hash.indexOf(id) !== -1) {
                var serverId = params.serverId || (a.serverId && a.serverId()) || '';
                location.replace('#/details?id=' + target + (serverId ? '&serverId=' + serverId : ''));
            }
        }).then(function () {
            delete redirecting[id];
        }, function () {
            delete redirecting[id];
        });
    }

    /*
     * Kutudaki kart hic gorunmesin diye tiklama sayfa acilmadan yakalanir: Xtream Filmler /
     * Diziler listesindeyken bir karta tiklaninca kutuphanedeki karsiligi sorulur, varsa
     * dogrudan onun karti acilir; yoksa (kategori klasoru gibi) tiklama normal devam eder.
     */
    var interceptParent = null;
    var libraryCache = {};

    function hashParam(name) {
        var m = new RegExp('[?&]' + name + '=([^&]+)').exec(location.hash || '');
        return m ? decodeURIComponent(m[1]) : null;
    }

    function updateIntercept() {
        interceptParent = null;
        var parentId = /[#/]list\?/.test(location.hash || '') ? hashParam('parentId') : null;
        if (!parentId || !api() || cfg.libraryCard === false) {
            return;
        }

        var a = api();
        loadFolderChannelId().then(function () {
            // Kutunun kok sayfasinda yalnizca kategori klasorleri var (kutuphane karsiligi yok).
            if (catalogChannelIds[parentId]) {
                return null;
            }

            return getJson('Users/' + a.getCurrentUserId() + '/Items/' + parentId);
        }).then(function (item) {
            if (item && catalogChannelIds[item.ChannelId] && hashParam('parentId') === parentId) {
                interceptParent = parentId;
            }
        }, function () { });
    }

    function lookupLibrary(id) {
        if (Object.prototype.hasOwnProperty.call(libraryCache, id)) {
            return Promise.resolve(libraryCache[id]);
        }

        return getJson('XtreamStrm/LibraryItem/' + id).then(function (r) {
            libraryCache[id] = (r && r.id) || null;
            return libraryCache[id];
        }, function () {
            return null;
        });
    }

    function onCardClick(e) {
        if (!interceptParent || hashParam('parentId') !== interceptParent || !e.target || !e.target.closest) {
            return;
        }

        var card = e.target.closest('[data-id]');
        if (!card || card.getAttribute('data-xtream-skip')) {
            return;
        }

        // Kart uzerindeki oynat / menu dugmeleri kendi isini yapsin.
        var action = e.target.closest('[data-action]');
        if (action && action !== card && action.getAttribute('data-action') !== 'link') {
            return;
        }

        var id = card.getAttribute('data-id');
        var origin = e.target;
        consume(e);
        lookupLibrary(id).then(function (target) {
            if (target) {
                var a = api();
                var serverId = card.getAttribute('data-serverid') || (a.serverId && a.serverId()) || '';
                location.hash = '#/details?id=' + target + (serverId ? '&serverId=' + serverId : '');
            } else {
                // Karsiligi yok: tiklama, tiklanan ogenin kendisine geri verilir (resim, ad, dugme).
                card.setAttribute('data-xtream-skip', '1');
                try {
                    origin.click();
                } finally {
                    card.removeAttribute('data-xtream-skip');
                }
            }
        });
    }

    window.addEventListener('click', onCardClick, true);

    function onRoute(wasVideo) {
        if (!onVideoPage()) {
            closeList();
            hideEdge();
        }

        openLibraryCard();
        updateIntercept();

        routeTimers.forEach(clearTimeout);
        routeTimers = [];

        // Kanal degisirken oynatici sayfasi yeniden acilabilir; o durumda bilgi korunur.
        if (!wasVideo || !onVideoPage()) {
            session.isLive = false;
            session.itemId = null;
            pending = -1;
            digits = '';
        }

        if (onVideoPage()) {
            // Oynatma bilgisi sunucuya birkac saniye icinde ulasir.
            [1500, 4000, 9000].forEach(function (ms) {
                routeTimers.push(setTimeout(refreshSession, ms));
            });
            loadChannels().then(null, function () { });
        }
    }

    function tick() {
        if (location.href !== lastHref) {
            var wasVideo = lastVideo;
            lastHref = location.href;
            lastVideo = onVideoPage();
            onRoute(wasVideo);
        } else if (onVideoPage() && api() && Date.now() - session.at > SESSION_MAX_AGE) {
            refreshSession();
        }
    }

    window.addEventListener('keydown', onKey, true);
    window.addEventListener('keyup', onKeyUp, true);
    window.addEventListener('mousemove', onPointer, true);
    setInterval(tick, 1000);
})();
