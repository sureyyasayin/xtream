/*
 * Xtream STRM - kesilen canli yayina kendiliginden yeniden baglanma (tarayici, hls.js).
 *
 * Saglayici bir kanali yeniden baslattiginda yayin listesi kisa sure 403/404 doner. Jellyfin'in
 * oynaticisi tek bir 4xx/5xx yanitta yayini kapatip hata gosterir; oysa tamponda 20-30 sn goruntu vardir
 * ve kanal cogu zaman yarim dakikada geri gelir. Burada hata Jellyfin'e ulasmadan karsilanir:
 *   1. tampon oynarken liste araliklarla yeniden istenir (once eski, sonra yeni belirtecle);
 *   2. liste kaldigi yerden suruyorsa yayin hic kesilmeden devam eder;
 *   3. kanal bastan baslamissa (sira numaralari sifirlanir) tampon bitince yeni liste yuklenir;
 *   4. sure dolarsa Jellyfin'in kendi hatasi gosterilir.
 * Yalnizca saglayicinin canli adreslerine (/live/../../N.m3u8) uygulanir. LG TV .ts oynattigi, iPhone
 * HLS'yi kendisi oynattigi icin orada devreye girmez. Kod ES5.
 */
(function () {
    'use strict';

    if (window.__xtreamLiveReconnect) {
        return;
    }
    window.__xtreamLiveReconnect = true;

    var LIVE = /\/live\/[^\/?#]+\/[^\/?#]+\/\d+\.m3u8(\?|#|$)/i;

    // Saglayici sik istekte hesabi kisitliyor; denemeler giderek seyreklesir.
    var DELAYS = [2000, 4000, 5000, 6000, 8000, 10000];
    var GIVE_UP = 90000;
    var FIRST_GIVE_UP = 25000;
    var STALL = 12000;

    var note = null;

    function showNote(text) {
        if (!note) {
            note = document.createElement('div');
            note.setAttribute('role', 'status');
            note.style.cssText = 'position:fixed;left:50%;top:12%;z-index:100000;pointer-events:none;max-width:86vw;box-sizing:border-box;' +
                '-webkit-transform:translateX(-50%);transform:translateX(-50%);padding:.7em 1.3em;border-radius:.6em;' +
                'background:rgba(12,14,20,.86);color:#fff;font-size:1.1em;line-height:1.35;text-align:center';
        }
        if (note.textContent !== text) {
            note.textContent = text;
        }
        if (!note.parentNode) {
            document.body.appendChild(note);
        }
    }

    function hideNote() {
        if (note && note.parentNode) {
            note.parentNode.removeChild(note);
        }
    }

    /** Yayin listesini ister: done(durum, son adres, metin). Durum 0 = ulasilamadi. */
    function fetchList(url, done) {
        var xhr = new XMLHttpRequest();
        xhr.open('GET', url, true);
        xhr.timeout = 10000;
        xhr.onloadend = function () {
            done(xhr.status, xhr.responseURL || url, xhr.status === 200 ? xhr.responseText || '' : '');
        };
        xhr.send();
        return xhr;
    }

    /** Listedeki ilk ve son parcanin sira numarasi; parca yoksa null. */
    function range(text) {
        var parts = (text.match(/#EXTINF/g) || []).length;
        var first = /#EXT-X-MEDIA-SEQUENCE:(\d+)/.exec(text);
        var start = first ? parseInt(first[1], 10) : 0;
        return parts ? { start: start, end: start + parts - 1 } : null;
    }

    function bufferLeft(video) {
        var b = video.buffered;
        for (var i = 0; i < b.length; i++) {
            if (b.start(i) <= video.currentTime + 0.5 && b.end(i) > video.currentTime) {
                return b.end(i) - video.currentTime;
            }
        }
        return 0;
    }

    function guard(hls, source, Hls) {
        var listUrl = null;     // belirtecli son liste adresi
        var lastSn = -1;
        var played = false;
        var busy = false;
        var loading = false;    // yeni liste yuklendi, goruntu bekleniyor
        var closed = false;
        var tries = 0;
        var since = 0;
        var lastCode = 0;
        var resumedAt = 0;
        var quick = 0;          // kaldigi yerden surdurulup hemen yeniden hata alan denemeler
        var timer = null;
        var xhr = null;
        var lastTime = 0;
        var movedAt = Date.now();

        function later(fn, ms) {
            clearTimeout(timer);
            timer = setTimeout(function () {
                if (!closed) {
                    fn();
                }
            }, ms);
        }

        function stop() {
            closed = true;
            clearTimeout(timer);
            clearInterval(watch);
            if (xhr) {
                xhr.abort();
            }
            if (busy) {
                hideNote();
            }
        }

        function giveUp() {
            stop();
            console.warn('[Xtream] canli yayin geri gelmedi (' + lastCode + ')');
            if (played) {
                // Jellyfin, baslamis yayindaki ilk hatayi "baslatilamadi" sozune yazip kullaniciya gostermez
                // (siyah ekran kalir). Ilk hakki bu kullanir; asil hata bir sonrakiyle gosterilir.
                hls.trigger(Hls.Events.ERROR, {
                    type: Hls.ErrorTypes.MEDIA_ERROR,
                    details: Hls.ErrorDetails.BUFFER_STALLED_ERROR,
                    fatal: true,
                    error: new Error('canli yayin durdu')
                });
            }
            hls.trigger(Hls.Events.ERROR, {
                type: Hls.ErrorTypes.NETWORK_ERROR,
                details: Hls.ErrorDetails.MANIFEST_LOAD_ERROR,
                fatal: true,
                error: new Error('canli yayin geri gelmedi'),
                response: { code: lastCode >= 400 ? lastCode : 503, text: '' }
            });
        }

        function begin(code) {
            lastCode = code || lastCode;
            if (busy) {
                return;
            }
            busy = true;
            loading = false;
            tries = 0;
            since = Date.now();
            quick = since - resumedAt < 15000 ? quick + 1 : 0;
            console.warn('[Xtream] canli yayin kesildi (' + (code || 'durdu') + '), yeniden baglaniliyor');
            hls.stopLoad();
            next();
        }

        function next() {
            // Duraklatilmis yayinda acele yok; ekranda tampondan goruntu varken de sure islemeye devam eder.
            if (Date.now() - since > (played ? GIVE_UP : FIRST_GIVE_UP)) {
                giveUp();
                return;
            }
            later(attempt, DELAYS[Math.min(tries, DELAYS.length - 1)]);
        }

        function attempt() {
            // Ilk denemede eski belirtec yeter (gecici hata); sonra saglayicidan yenisi istenir.
            var url = tries === 0 && listUrl ? listUrl : source;
            tries++;
            xhr = fetchList(url, function (status, finalUrl, text) {
                xhr = null;
                if (closed || !busy) {
                    return;
                }
                var r = status === 200 ? range(text) : null;
                if (!r) {
                    lastCode = status || lastCode;
                    next();
                } else if (played && quick < 2 && lastSn >= 0 && r.start <= lastSn + 1 && r.end >= lastSn - 2 && resume(finalUrl)) {
                    return;
                } else {
                    reload(finalUrl, Date.now());
                }
            });
        }

        /** Liste kaldigi yerden suruyor: ayni oynatmaya yeni adresle devam. */
        function resume(url) {
            var level = hls.levels && hls.levels[0];
            if (!level) {
                return false;
            }
            level.url = [url];
            listUrl = url;
            resumedAt = movedAt = Date.now();
            busy = false;
            console.warn('[Xtream] canli yayin kaldigi yerden suruyor');
            hls.startLoad(-1);
            return true;
        }

        /** Kanal bastan baslamis: tampondaki goruntu bitince yeni liste yuklenir. */
        function reload(url, keptAt) {
            var video = hls.media;
            if (played && video && (video.paused || bufferLeft(video) > 1)) {
                // Beklerken saglayicinin oturumu dusmesin diye liste arada bir okunur.
                if (Date.now() - keptAt > 8000) {
                    xhr = fetchList(url, function (status, finalUrl) {
                        xhr = null;
                        if (closed) {
                            return;
                        }
                        if (status === 200) {
                            reload(finalUrl, Date.now());
                        } else {
                            lastCode = status || lastCode;
                            since = Date.now();
                            next();
                        }
                    });
                } else {
                    later(function () { reload(url, keptAt); }, 500);
                }
                return;
            }

            console.warn('[Xtream] canli yayin yeniden yukleniyor');
            lastSn = -1;
            lastTime = 0;
            listUrl = url;
            loading = true;
            hls.loadSource(url);
            // Goruntu gelmezse siradaki deneme.
            later(next, 15000);
        }

        hls.on(Hls.Events.LEVEL_LOADED, function (e, data) {
            var d = data.details;
            if (closed || !d || !d.fragments || !d.fragments.length) {
                return;
            }
            listUrl = d.url || listUrl;
            if (!busy && lastSn >= 0 && d.endSN < lastSn - 2) {
                // Liste hatasiz geldi ama kanal bastan baslamis; hls.js bunu kendisi surduremez.
                busy = true;
                tries = 0;
                since = Date.now();
                hls.stopLoad();
                reload(listUrl, since);
                return;
            }
            lastSn = busy ? d.endSN : Math.max(lastSn, d.endSN);
        });

        // loadSource icinde eklendigi icin Jellyfin'in hata dinleyicisinden once calisir.
        hls.on(Hls.Events.ERROR, function (e, data) {
            var code = (data.response && data.response.code) || 0;
            if (closed || data.type !== Hls.ErrorTypes.NETWORK_ERROR || !(data.fatal || code >= 400)) {
                return;
            }
            data.fatal = false;
            data.type = 'xtreamReconnect';
            data.response = undefined;
            if (busy) {
                lastCode = code || lastCode;
                if (!xhr) {
                    next();
                }
            } else {
                begin(code);
            }
        });

        var watch = setInterval(function () {
            var video = hls.media;
            var now = Date.now();
            if (!video) {
                return;
            }
            if (video.currentTime !== lastTime) {
                if (video.currentTime > lastTime && lastTime > 0) {
                    played = true;
                    movedAt = now;
                    if (busy && loading) {
                        busy = loading = false;
                        clearTimeout(timer);
                        console.warn('[Xtream] canli yayin geri geldi');
                    }
                    hideNote();
                }
                lastTime = video.currentTime;
                return;
            }
            if (video.paused && played && !busy) {
                movedAt = now;
                return;
            }
            if (busy && now - movedAt > 1500 && now - since > 1500 && !(video.paused && video.readyState > 2)) {
                showNote(played ? 'Yayın kesildi, yeniden bağlanılıyor…' : 'Kanal açılmadı, yeniden deneniyor…');
            } else if (!busy && played && now - movedAt > STALL) {
                begin(0);
            }
        }, 500);

        return { stop: stop };
    }

    function patch(Hls) {
        var proto = Hls && Hls.prototype;
        if (!proto || typeof proto.loadSource !== 'function' || proto.__xtream) {
            return;
        }
        proto.__xtream = true;

        var loadSource = proto.loadSource;
        proto.loadSource = function (url) {
            if (!this.__xtreamGuard && LIVE.test(String(url))) {
                this.__xtreamGuard = guard(this, String(url), Hls);
            }
            return loadSource.apply(this, arguments);
        };

        var destroy = proto.destroy;
        proto.destroy = function () {
            if (this.__xtreamGuard) {
                this.__xtreamGuard.stop();
            }
            return destroy.apply(this, arguments);
        };
    }

    // Jellyfin hls.js'i ilk HLS yayininda yukler ve window.Hls'e yazar; atama yakalanir.
    try {
        var current = window.Hls;
        patch(current);
        Object.defineProperty(window, 'Hls', {
            configurable: true,
            enumerable: true,
            get: function () { return current; },
            set: function (value) {
                current = value;
                patch(value);
            }
        });
    } catch (e) {
        // Yakalanamazsa Jellyfin'in kendi davranisi surer.
    }
})();
