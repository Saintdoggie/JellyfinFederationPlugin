(function () {
  'use strict';

  // Idempotent: index.html injection only happens once per server, but this
  // guards against the script somehow landing on the page twice anyway.
  if (window.__federationBadgeInit) {
    return;
  }

  window.__federationBadgeInit = true;

  var STYLE_ID = 'federation-badge-style';

  // A solid cloud reads at any size as "this content lives elsewhere and is
  // streamed" - the previous outlined cloud-with-an-up-arrow read more like
  // "upload" than "streamed from somewhere else", which was the opposite of
  // the fact being conveyed. Filled shape rather than stroked so the corner
  // badge (12px) doesn't come out as a few faint hairlines over poster art.
  var ICON_SVG =
    '<svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true" focusable="false">' +
    '<path d="M6.5 19h11a4.5 4.5 0 0 0 .5-8.97 6 6 0 0 0-11.66-1.5A3.75 3.75 0 0 0 6.5 19z"></path>' +
    '</svg>';

  // Same "eye with a line through it" glyph as the native visibility_off
  // material icon already used for the receiving-side Hide action, so the two
  // opposite-direction "make this invisible" actions read as the same idea.
  // Filled rather than stroked for the same 12px-legibility reason as the
  // cloud glyph above.
  var EYE_OFF_SVG =
    '<svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true" focusable="false">' +
    '<path d="M2 4.27 3.28 3 21 20.72 19.73 22l-3.08-3.08c-1.44.61-2.99.93-4.65.93-5 0-9.27-3.11-11-7.5.72-1.84 1.87-3.45 3.31-4.71L2 4.27ZM12 9a3 3 0 0 1 3 3c0 .35-.06.68-.16 1L11 9.16c.32-.1.65-.16 1-.16Zm0-4.5c5 0 9.27 3.11 11 7.5a11.8 11.8 0 0 1-2.88 4.19l-1.42-1.42A9.8 9.8 0 0 0 20.82 12C19.17 8.36 15.75 6 12 6c-1.1 0-2.16.2-3.15.56L7.34 5.06A11.6 11.6 0 0 1 12 4.5ZM9.5 12a2.5 2.5 0 0 0 2.94 2.46l-2.9-2.9c-.03.14-.04.29-.04.44Z"></path>' +
    '</svg>';

  // -------------------------------------------------------------------------
  // Theme tokens
  //
  // Everything this script draws takes its look from the active jellyfin-web
  // theme instead of fixed colours. jellyfin-web themes (the stock ones and
  // community CSS pasted into Custom CSS) are plain CSS on shared class names
  // and mostly expose no variables, so the theme is read from computed styles:
  // real elements where they exist, otherwise hidden probe elements carrying
  // the same classes. The result is one small set of --fed-* custom
  // properties on :root that every injected rule uses. Each one resolves as
  // var(--federation-<name>, <derived>), so a theme or the server's Custom CSS
  // can set --federation-accent (etc.) on :root and win. See "Theming" in
  // README.md. Re-derived (debounced) when the theme link, <head> styles, or
  // the <html>/<body> classes change.
  //
  // FED-TOKENS-BEGIN: the only place colour values may appear in this file.
  // -------------------------------------------------------------------------
  var TOKEN_STYLE_ID = 'federation-theme-tokens';
  var THEME_FALLBACK = {
    surface: '#101010',
    raised: '#202020',
    text: '#ffffff',
    accent: '#00a4dc',
    danger: '#c62828',
    black: '#000000',
    white: '#ffffff',
    scrim: 'rgba(0, 0, 0, 0.6)',
    shadowDark: '0 .3em 1.2em rgba(0, 0, 0, 0.5)',
    shadowLight: '0 .2em .9em rgba(0, 0, 0, 0.18)',
    osdShadow: '0 1px 4px rgba(0, 0, 0, 0.5)'
  };

  function clampByte(n) {
    return Math.max(0, Math.min(255, Math.round(n)));
  }

  function clampUnit(n) {
    return Math.max(0, Math.min(1, n));
  }

  function hslToRgb(h, s, l) {
    h = ((h % 360) + 360) % 360 / 360;
    if (s === 0) {
      return [l, l, l];
    }

    var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
    var p = 2 * l - q;
    function hue(t) {
      if (t < 0) { t += 1; }
      if (t > 1) { t -= 1; }
      if (t < 1 / 6) { return p + (q - p) * 6 * t; }
      if (t < 1 / 2) { return q; }
      if (t < 2 / 3) { return p + (q - p) * (2 / 3 - t) * 6; }
      return p;
    }

    return [hue(h + 1 / 3), hue(h), hue(h - 1 / 3)];
  }

  function channel(part, scale) {
    part = String(part).trim();
    if (part.charAt(part.length - 1) === '%') {
      return parseFloat(part) / 100 * scale;
    }

    return parseFloat(part);
  }

  var colorCanvas = null;

  // Anything the fast paths below do not understand (named colours, oklch(),
  // color-mix(), lab() ...) is handed to the browser: paint it into a 1x1
  // canvas and read the sRGB pixel back. No canvas (jsdom) means no colour.
  function canvasColor(text) {
    try {
      if (typeof window.CanvasRenderingContext2D === 'undefined') {
        return null;
      }

      if (!colorCanvas) {
        colorCanvas = document.createElement('canvas');
        colorCanvas.width = 1;
        colorCanvas.height = 1;
      }

      var ctx = colorCanvas.getContext('2d', { willReadFrequently: true });
      if (!ctx) {
        return null;
      }

      ctx.fillStyle = THEME_FALLBACK.black;
      ctx.fillStyle = text;
      var first = ctx.fillStyle;
      ctx.fillStyle = THEME_FALLBACK.white;
      ctx.fillStyle = text;
      if (ctx.fillStyle !== first) {
        return null; // not a colour: the sentinel survived
      }

      ctx.clearRect(0, 0, 1, 1);
      ctx.fillRect(0, 0, 1, 1);
      var d = ctx.getImageData(0, 0, 1, 1).data;
      var a = d[3] / 255;
      if (a === 0) {
        return { r: 0, g: 0, b: 0, a: 0 };
      }

      return { r: d[0], g: d[1], b: d[2], a: a };
    } catch (e) {
      return null;
    }
  }

  // Any CSS colour string -> {r,g,b,a} (0-255, alpha 0-1), or null.
  function parseColor(value) {
    if (value == null) {
      return null;
    }

    if (typeof value === 'object' && typeof value.r === 'number') {
      return value;
    }

    var s = String(value).trim().toLowerCase();
    if (!s || s === 'none' || s === 'currentcolor' || s === 'inherit' || s === 'initial' || s === 'unset' || s === 'revert') {
      return null;
    }

    if (s === 'transparent') {
      return { r: 0, g: 0, b: 0, a: 0 };
    }

    var m = /^#([0-9a-f]{3,8})$/.exec(s);
    if (m) {
      var h = m[1];
      if (h.length === 3 || h.length === 4) {
        h = h.split('').map(function (c) { return c + c; }).join('');
      }

      if (h.length !== 6 && h.length !== 8) {
        return null;
      }

      return {
        r: parseInt(h.substr(0, 2), 16),
        g: parseInt(h.substr(2, 2), 16),
        b: parseInt(h.substr(4, 2), 16),
        a: h.length === 8 ? parseInt(h.substr(6, 2), 16) / 255 : 1
      };
    }

    m = /^(rgba?|hsla?)\(([^()]*)\)$/.exec(s);
    if (m) {
      var parts = m[2].replace(/\//g, ' ').split(/[\s,]+/).filter(Boolean);
      if (parts.length < 3) {
        return null;
      }

      var alpha = parts.length > 3 ? channel(parts[3], 1) : 1;
      var rgb;
      if (m[1].charAt(0) === 'r') {
        rgb = [channel(parts[0], 255), channel(parts[1], 255), channel(parts[2], 255)];
      } else {
        var hsl = hslToRgb(parseFloat(parts[0]), clampUnit(channel(parts[1], 1)), clampUnit(channel(parts[2], 1)));
        rgb = [hsl[0] * 255, hsl[1] * 255, hsl[2] * 255];
      }

      if (isNaN(rgb[0]) || isNaN(rgb[1]) || isNaN(rgb[2]) || isNaN(alpha)) {
        return null;
      }

      return { r: clampByte(rgb[0]), g: clampByte(rgb[1]), b: clampByte(rgb[2]), a: clampUnit(alpha) };
    }

    m = /^color\(srgb\s+([^()]*)\)$/.exec(s);
    if (m) {
      var p = m[1].replace(/\//g, ' ').split(/\s+/).filter(Boolean);
      if (p.length >= 3) {
        return {
          r: clampByte(channel(p[0], 1) * 255),
          g: clampByte(channel(p[1], 1) * 255),
          b: clampByte(channel(p[2], 1) * 255),
          a: p.length > 3 ? clampUnit(channel(p[3], 1)) : 1
        };
      }
    }

    return canvasColor(s);
  }

  function colorCss(c, alpha) {
    var a = alpha == null ? c.a : alpha;
    a = Math.round(clampUnit(a) * 1000) / 1000;
    if (a >= 1) {
      return 'rgb(' + clampByte(c.r) + ', ' + clampByte(c.g) + ', ' + clampByte(c.b) + ')';
    }

    return 'rgba(' + clampByte(c.r) + ', ' + clampByte(c.g) + ', ' + clampByte(c.b) + ', ' + a + ')';
  }

  // fg painted over an opaque bg.
  function composite(fg, bg) {
    var a = fg.a;
    return {
      r: fg.r * a + bg.r * (1 - a),
      g: fg.g * a + bg.g * (1 - a),
      b: fg.b * a + bg.b * (1 - a),
      a: 1
    };
  }

  function mixColor(a, b, t) {
    return { r: a.r + (b.r - a.r) * t, g: a.g + (b.g - a.g) * t, b: a.b + (b.b - a.b) * t, a: 1 };
  }

  function luminance(c) {
    function lin(v) {
      v /= 255;
      return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4);
    }

    return 0.2126 * lin(c.r) + 0.7152 * lin(c.g) + 0.0722 * lin(c.b);
  }

  // WCAG contrast ratio between two opaque colours (1-21).
  function contrastRatio(a, b) {
    var la = luminance(a);
    var lb = luminance(b);
    return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05);
  }

  function isDarkColor(c) {
    return luminance(c) < 0.2;
  }

  function saturation(c) {
    var max = Math.max(c.r, c.g, c.b);
    var min = Math.min(c.r, c.g, c.b);
    return max === 0 ? 0 : (max - min) / max;
  }

  // Black or white, whichever reads better on bg.
  function bestMono(bg) {
    var black = parseColor(THEME_FALLBACK.black);
    var white = parseColor(THEME_FALLBACK.white);
    return contrastRatio(black, bg) >= contrastRatio(white, bg) ? black : white;
  }

  // The first candidate that reads on bg at `min`, else black/white.
  function readableOn(bg, candidates, min) {
    for (var i = 0; i < (candidates || []).length; i++) {
      var c = parseColor(candidates[i]);
      if (c && c.a > 0.3) {
        var solid = composite(c, bg);
        if (contrastRatio(solid, bg) >= min) {
          return solid;
        }
      }
    }

    return bestMono(bg);
  }

  // fg nudged toward black or white (whichever bg favours) until it reaches
  // `min` contrast on bg: keeps the hue of an accent or error colour while
  // making it legible as text or an outline on that surface.
  function ensureContrast(fg, bg, min) {
    if (contrastRatio(fg, bg) >= min) {
      return fg;
    }

    var target = bestMono(bg);
    for (var t = 0.1; t <= 1.0001; t += 0.1) {
      var next = mixColor(fg, target, t);
      if (contrastRatio(next, bg) >= min) {
        return next;
      }
    }

    return target;
  }

  function firstColor(candidates, minAlpha) {
    for (var i = 0; i < (candidates || []).length; i++) {
      var c = parseColor(candidates[i]);
      if (c && c.a > (minAlpha == null ? 0.02 : minAlpha)) {
        return c;
      }
    }

    return null;
  }

  // First visible colour in the list, made opaque by painting it over the
  // next visible one (and finally over the fallback).
  function opaqueColor(candidates, fallback) {
    var list = candidates || [];
    for (var i = 0; i < list.length; i++) {
      var c = parseColor(list[i]);
      if (c && c.a > 0.02) {
        return c.a >= 1 ? c : composite(c, opaqueColor(list.slice(i + 1), fallback));
      }
    }

    return parseColor(fallback);
  }

  // A saturated accent wins over a neutral one: a theme that greys out
  // .button-submit usually still colours its played indicator.
  function pickAccent(candidates, surface) {
    var neutral = null;
    for (var i = 0; i < (candidates || []).length; i++) {
      var c = parseColor(candidates[i]);
      if (!c || c.a <= 0.3) {
        continue;
      }

      var solid = composite(c, surface);
      if (saturation(solid) >= 0.15) {
        return solid;
      }

      if (!neutral && contrastRatio(solid, surface) >= 1.5) {
        neutral = solid;
      }
    }

    return neutral || parseColor(THEME_FALLBACK.accent);
  }

  function pickLength(candidates, fallback) {
    for (var i = 0; i < (candidates || []).length; i++) {
      var v = String(candidates[i] == null ? '' : candidates[i]).trim();
      if (/^-?[\d.]+(px|em|rem|%)$/.test(v) || v === '0') {
        return v;
      }
    }

    return fallback;
  }

  // A border radius that rounds a small square badge or chip fully (50%,
  // 100em) is reported as "round".
  function pickRound(candidates, roundValue, fallback) {
    var v = pickLength(candidates, '');
    if (!v) {
      return fallback;
    }

    var n = parseFloat(v);
    if ((/%$/.test(v) && n >= 50) || (/px$/.test(v) && n >= 100) || (/r?em$/.test(v) && n >= 6)) {
      return roundValue;
    }

    return v;
  }

  // Pure: raw samples (lists of candidate strings, most specific first) ->
  // token values. See sampleTheme() for what each list holds.
  function deriveTokens(sample) {
    sample = sample || {};
    var surface = opaqueColor(sample.surface, THEME_FALLBACK.surface);
    var raised = opaqueColor((sample.raised || []).concat([colorCss(surface)]), THEME_FALLBACK.raised);
    var dark = isDarkColor(surface);

    var textRaw = firstColor(sample.text, 0.3);
    var text = textRaw ? { r: textRaw.r, g: textRaw.g, b: textRaw.b, a: 1 } : bestMono(surface);
    if (contrastRatio(text, surface) < 3) {
      text = bestMono(surface);
    }

    var mutedAlpha = textRaw && textRaw.a < 0.95 ? Math.max(0.6, textRaw.a) : 0.7;
    while (mutedAlpha < 1 && contrastRatio(composite({ r: text.r, g: text.g, b: text.b, a: mutedAlpha }, surface), surface) < 4.5) {
      mutedAlpha += 0.05;
    }

    var accent = pickAccent(sample.accent, surface);
    // The theme's own text colour for its accent is kept when it is at
    // least as legible as jellyfin-web's stock white on blue (2.9); our
    // buttons then look like the theme's. Anything fainter becomes black or white.
    var accentText = readableOn(accent, sample.accentText, 2.5);
    var accentStrong = ensureContrast(accent, surface, 3);
    // The chosen server tab writes in the accent on a wash of the accent. That
    // pairing needs its own colour: "strong" is only promised against the bare
    // surface, and on a light theme it read at under 3:1 on the wash.
    var accentSoft = { r: accent.r, g: accent.g, b: accent.b, a: dark ? 0.16 : 0.12 };
    var accentOnSoft = ensureContrast(accent, composite(accentSoft, surface), 4.5);

    var border = firstColor(sample.border);
    var danger = opaqueColor(sample.danger, THEME_FALLBACK.danger);

    var scrim = null;
    (sample.scrim || []).some(function (entry) {
      var c = parseColor(entry && entry.color);
      var opacity = entry && entry.opacity != null && entry.opacity !== '' ? parseFloat(entry.opacity) : 1;
      if (c && !isNaN(opacity) && c.a * opacity >= 0.25) {
        scrim = { r: c.r, g: c.g, b: c.b, a: Math.min(0.85, c.a * opacity) };
        return true;
      }
      return false;
    });

    var toast = opaqueColor((sample.toast || []).concat([colorCss(raised)]), THEME_FALLBACK.raised);
    var toastText = readableOn(toast, (sample.toastText || []).concat([colorCss(text)]), 4.5);

    // Over video or poster art: the theme's dialog surface when its text
    // stays readable with that surface painted at `osdAlpha` over pure black
    // and pure white (the worst pictures possible); otherwise a dark scrim.
    var osdAlpha = 0.92;
    var black = parseColor(THEME_FALLBACK.black);
    var white = parseColor(THEME_FALLBACK.white);
    function readsOverAnything(bg, fg, alpha) {
      var c = { r: bg.r, g: bg.g, b: bg.b, a: alpha };
      return contrastRatio(fg, composite(c, black)) >= 4.5 && contrastRatio(fg, composite(c, white)) >= 4.5;
    }

    var osdBase = raised;
    var osdText = readableOn(raised, [colorCss(text)], 4.5);
    if (!readsOverAnything(osdBase, osdText, osdAlpha)) {
      osdBase = black;
      osdAlpha = 0.78;
      osdText = white;
    }

    var osdSolid = composite({ r: osdBase.r, g: osdBase.g, b: osdBase.b, a: osdAlpha }, osdBase);
    var osdAccent = ensureContrast(accent, osdSolid, 3);

    return {
      surface: colorCss(surface),
      'surface-raised': colorCss(raised),
      text: colorCss(text),
      'text-muted': colorCss(text, Math.min(1, mutedAlpha)),
      accent: colorCss(accent),
      'accent-text': colorCss(accentText),
      'accent-strong': colorCss(accentStrong),
      'accent-soft': colorCss(accentSoft, accentSoft.a),
      'accent-on-soft': colorCss(accentOnSoft),
      border: border ? colorCss(border) : colorCss(text, 0.16),
      hover: colorCss(text, 0.08),
      placeholder: colorCss(text, 0.07),
      danger: colorCss(danger),
      'danger-text': colorCss(ensureContrast(danger, raised, 4.5)),
      'toast-surface': colorCss(toast),
      'toast-text': colorCss(toastText),
      'overlay-scrim': scrim ? colorCss(scrim) : THEME_FALLBACK.scrim,
      shadow: dark ? THEME_FALLBACK.shadowDark : THEME_FALLBACK.shadowLight,
      radius: pickLength(sample.radius, '.2em'),
      'radius-pill': pickRound(sample.radiusPill, '999px', '999px'),
      'radius-badge': pickRound(sample.radiusBadge, '50%', '.45em'),
      font: (sample.font || []).filter(function (f) { return f && String(f).trim(); })[0] || 'inherit',
      'osd-surface': colorCss(osdBase, osdAlpha),
      'osd-text': colorCss(osdText),
      'osd-text-muted': colorCss(osdText, 0.82),
      'osd-border': colorCss(osdText, 0.2),
      'osd-track': colorCss(osdText, 0.25),
      'osd-accent': colorCss(osdAccent),
      'osd-shadow': THEME_FALLBACK.osdShadow,
      stage: colorCss(black)
    };
  }

  // Pure: token map -> the :root rule. Each --fed-<name> defers to a
  // --federation-<name> a theme or Custom CSS may define.
  function tokenCss(tokens) {
    return ':root{' + Object.keys(tokens).map(function (name) {
      return '--fed-' + name + ':var(--federation-' + name + ',' + tokens[name] + ');';
    }).join('') + '}';
  }
  // FED-TOKENS-END
  // -------------------------------------------------------------------------

  // Reads one computed property from a real element matching `selector`
  // (outside our own UI), else from a hidden probe built with `classes`
  // (space-separated; '>' nests the next element inside the previous one).
  function readThemeProp(probeHost, selector, classes, prop) {
    var el = null;
    try {
      el = selector ? document.querySelector(selector + ':not([class*="federation-"])') : null;
    } catch (e) {
      el = null;
    }

    if (!el && probeHost && classes) {
      var parent = probeHost;
      classes.split('>').forEach(function (cls) {
        var node = document.createElement(/button/.test(cls) ? 'button' : 'div');
        node.className = cls.trim();
        parent.appendChild(node);
        parent = node;
      });
      el = parent;
    }

    if (!el) {
      return '';
    }

    try {
      return window.getComputedStyle(el).getPropertyValue(prop) || '';
    } catch (e) {
      return '';
    }
  }

  function readThemeVar(name) {
    try {
      var v = window.getComputedStyle(document.documentElement).getPropertyValue(name);
      if (v && v.trim()) {
        return v.trim();
      }

      return document.body ? (window.getComputedStyle(document.body).getPropertyValue(name) || '').trim() : '';
    } catch (e) {
      return '';
    }
  }

  // Collects candidate values for deriveTokens(), most specific first: an
  // explicit --federation-* override, then what the live theme actually
  // paints on jellyfin-web's own classes, then jellyfin-web's own variables.
  function sampleTheme() {
    var host = document.createElement('div');
    host.className = 'federation-theme-probe';
    host.setAttribute('aria-hidden', 'true');
    host.style.cssText = 'position:absolute;left:-9999px;top:0;width:10px;height:10px;overflow:hidden;visibility:hidden;pointer-events:none;';
    (document.body || document.documentElement).appendChild(host);
    function prop(selector, classes, name) {
      var holder = document.createElement('div');
      host.appendChild(holder);
      return readThemeProp(holder, selector, classes, name);
    }

    var html = document.documentElement;
    var htmlStyle = null;
    var bodyStyle = null;
    try {
      htmlStyle = window.getComputedStyle(html);
      bodyStyle = document.body ? window.getComputedStyle(document.body) : null;
    } catch (e) { /* jsdom or a detached document */ }

    var sample = {
      surface: [
        readThemeVar('--federation-surface'),
        prop('.backgroundContainer', 'backgroundContainer', 'background-color'),
        htmlStyle ? htmlStyle.backgroundColor : '',
        bodyStyle ? bodyStyle.backgroundColor : '',
        prop('.skinBody', 'skinBody', 'background-color'),
        readThemeVar('--jf-palette-background-default')
      ],
      raised: [
        readThemeVar('--federation-surface-raised'),
        prop('', 'focuscontainer dialog formDialog', 'background-color'),
        prop('', 'focuscontainer dialog actionSheet', 'background-color'),
        readThemeVar('--jf-palette-background-paper')
      ],
      text: [
        readThemeVar('--federation-text'),
        readThemeVar('--jf-palette-text-primary'),
        bodyStyle ? bodyStyle.color : '',
        htmlStyle ? htmlStyle.color : ''
      ],
      accent: [
        readThemeVar('--federation-accent'),
        prop('', 'emby-button raised button-submit', 'background-color'),
        prop('', 'indicator playedIndicator', 'background-color'),
        prop('', 'itemProgressBar>itemProgressBarForeground', 'background-color'),
        readThemeVar('--theme-primary-color'),
        readThemeVar('--accent-color'),
        readThemeVar('--accentColor'),
        readThemeVar('--accent'),
        readThemeVar('--primary-color'),
        readThemeVar('--jf-palette-primary-main')
      ],
      accentText: [
        readThemeVar('--federation-accent-text'),
        prop('', 'emby-button raised button-submit', 'color'),
        prop('', 'indicator playedIndicator', 'color'),
        readThemeVar('--jf-palette-primary-contrastText')
      ],
      danger: [
        readThemeVar('--federation-danger'),
        prop('', 'emby-button raised button-delete', 'background-color'),
        readThemeVar('--jf-palette-error-main')
      ],
      border: [
        readThemeVar('--federation-border'),
        prop('', 'actionsheetDivider', 'background-color'),
        readThemeVar('--jf-palette-divider')
      ],
      toast: [prop('', 'toast', 'background-color')],
      toastText: [prop('', 'toast', 'color')],
      scrim: [
        { color: readThemeVar('--federation-overlay-scrim'), opacity: 1 },
        {
          color: prop('', 'dialogBackdrop dialogBackdropOpened', 'background-color'),
          opacity: prop('', 'dialogBackdrop dialogBackdropOpened', 'opacity')
        }
      ],
      radius: [
        readThemeVar('--federation-radius'),
        prop('', 'cardBox>cardScalable>cardImageContainer', 'border-top-left-radius'),
        prop('', 'emby-button raised', 'border-top-left-radius')
      ],
      radiusPill: [
        readThemeVar('--federation-radius-pill'),
        prop('', 'paper-icon-button-light', 'border-top-left-radius')
      ],
      radiusBadge: [
        readThemeVar('--federation-radius-badge'),
        prop('', 'indicator playedIndicator', 'border-top-left-radius')
      ],
      font: [
        readThemeVar('--federation-font'),
        bodyStyle ? bodyStyle.fontFamily : '',
        htmlStyle ? htmlStyle.fontFamily : ''
      ]
    };

    if (host.parentNode) {
      host.parentNode.removeChild(host);
    }

    return sample;
  }

  function refreshThemeTokens() {
    var css;
    try {
      css = tokenCss(deriveTokens(sampleTheme()));
    } catch (e) {
      css = tokenCss(deriveTokens({}));
    }

    var style = document.getElementById(TOKEN_STYLE_ID);
    if (!style) {
      style = document.createElement('style');
      style.id = TOKEN_STYLE_ID;
      (document.head || document.documentElement).appendChild(style);
    }

    // Rewriting identical text would be a <head> mutation for nothing.
    if (style.textContent !== css) {
      style.textContent = css;
    }
  }

  var themeRefreshTimer = null;
  function scheduleThemeRefresh(delayMs) {
    if (themeRefreshTimer) {
      clearTimeout(themeRefreshTimer);
    }

    themeRefreshTimer = setTimeout(function () {
      themeRefreshTimer = null;
      refreshThemeTokens();
    }, delayMs == null ? 200 : delayMs);
  }

  function isOwnThemeNode(node) {
    while (node && node.nodeType !== 1) {
      node = node.parentNode;
    }

    return !!(node && node.id && /^federation-/.test(node.id));
  }

  // A swapped theme <link> applies only once it has loaded.
  function bindStylesheetLoads() {
    var links = document.querySelectorAll('link[rel~="stylesheet"], link#cssTheme');
    for (var i = 0; i < links.length; i++) {
      if (!links[i].__federationThemeLoad) {
        links[i].__federationThemeLoad = true;
        links[i].addEventListener('load', function () { scheduleThemeRefresh(50); });
      }
    }
  }

  function watchTheme() {
    if (document.__federationThemeWatch || typeof MutationObserver === 'undefined') {
      return;
    }

    document.__federationThemeWatch = true;
    bindStylesheetLoads();
    var watcher = new MutationObserver(function (records) {
      var relevant = records.some(function (record) {
        if (record.type === 'attributes') {
          return !isOwnThemeNode(record.target);
        }

        if (record.type === 'characterData') {
          return !isOwnThemeNode(record.target);
        }

        var nodes = [].slice.call(record.addedNodes).concat([].slice.call(record.removedNodes));
        return !isOwnThemeNode(record.target) && nodes.some(function (n) { return !isOwnThemeNode(n); });
      });
      if (relevant) {
        bindStylesheetLoads();
        scheduleThemeRefresh();
      }
    });
    if (document.head) {
      watcher.observe(document.head, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ['href', 'media', 'disabled', 'rel'] });
    }

    watcher.observe(document.documentElement, { attributes: true });
    if (document.body) {
      watcher.observe(document.body, { attributes: true, attributeFilter: ['class', 'style', 'data-theme'] });
    }

    try {
      var scheme = window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)');
      if (scheme && typeof scheme.addEventListener === 'function') {
        scheme.addEventListener('change', function () { scheduleThemeRefresh(); });
      }
    } catch (e) { /* no media query support */ }

    // Custom CSS and late theme chunks often land after the first paint.
    window.addEventListener('load', function () { scheduleThemeRefresh(); });
    scheduleThemeRefresh(1500);
  }

  function ensureThemeTokens() {
    if (!document.getElementById(TOKEN_STYLE_ID)) {
      refreshThemeTokens();
    }

    watchTheme();
  }

  window.__federationTheme = {
    parseColor: parseColor,
    contrastRatio: contrastRatio,
    luminance: luminance,
    ensureContrast: ensureContrast,
    readableOn: readableOn,
    pickAccent: pickAccent,
    deriveTokens: deriveTokens,
    tokenCss: tokenCss,
    refresh: refreshThemeTokens
  };

  function injectStyle() {
    ensureThemeTokens();
    if (document.getElementById(STYLE_ID)) {
      return;
    }

    var style = document.createElement('style');
    style.id = STYLE_ID;
    // Presentation matches jellyfin-web's own detail-page vocabulary rather
    // than drawing custom chrome: the source tag renders like one more muted
    // entry in the itemMiscInfo line (year / runtime / resolution), and
    // Download / Hide are entries in the native "..." action sheet, built
    // from the exact same markup/classes jellyfin-web uses for its own
    // entries (Refresh metadata, Delete, ...) so they're indistinguishable
    // in shape, font, and hover/focus state.
    style.textContent = [
      // Corner overlay for gallery/grid cards. Top-left, since Jellyfin's own
      // played-checkmark and unwatched-count badges (which use the theme
      // accent color) live top-right/bottom-right. Deliberately NOT the theme
      // accent - a matching-color blue disc top-left read as another "state"
      // badge like the played checkmark rather than "info about where this
      // item comes from". It takes the theme's surface (or a dark scrim when
      // that would not read over arbitrary art, see deriveTokens) and the
      // shape of the theme's own played indicator, so it sits beside
      // Jellyfin's coloured state badges without competing with them.
      '.federation-badge-corner{position:absolute;top:.45em;left:.45em;width:clamp(1.65em,1.55vw,2em);height:clamp(1.65em,1.55vw,2em);border-radius:var(--fed-radius-badge);',
      'background:var(--fed-osd-surface);color:var(--fed-osd-text);',
      'display:flex;align-items:center;justify-content:center;',
      'z-index:3;pointer-events:none;line-height:0;box-sizing:border-box;',
      'border:1px solid var(--fed-osd-border);',
      'box-shadow:var(--fed-osd-shadow);}',
      '.federation-badge-corner svg{display:block;width:56%;height:56%;opacity:1;}',

      // Progress ring shown centered over a card/poster while an item is
      // actively being downloaded. Keeps its own backing plate since it
      // overlays arbitrary poster art, not page chrome.
      '.federation-download-ring{position:absolute;top:50%;left:50%;transform:translate(-50%,-50%);',
      'z-index:4;pointer-events:none;filter:drop-shadow(var(--fed-osd-shadow));}',
      '.federation-ring-bg{fill:var(--fed-osd-surface);stroke:var(--fed-osd-border);stroke-width:1;}',
      '.federation-ring-fg{fill:none;stroke:var(--fed-osd-accent);stroke-width:3;stroke-linecap:round;}',
      '.federation-ring-text{fill:var(--fed-osd-text);font-size:9px;font-weight:700;font-family:var(--fed-font);font-variant-numeric:tabular-nums;}',

      // Source tag in the detail page's itemMiscInfo line: it carries
      // jellyfin-web's own mediaInfoItem class, so it gets the same spacing,
      // colour and font as the year/runtime entries around it in any theme.
      // Inline svg sized off the surrounding font so it stays proportional.
      // Detail pages can paint a dark backdrop even under the light
      // theme. Use the foreground and background tested together on art.
      '.federation-version-count{display:inline-block;font-size:.82em;line-height:1.5;white-space:nowrap;margin-inline-start:.6em;color:var(--fed-osd-text);background:var(--fed-osd-surface);border:1px solid var(--fed-osd-border);border-radius:var(--fed-radius-pill);padding:.08em .65em;}',
      '.federation-copy-summary{display:none;}',
      '.trackSelections [data-federation-copy-picker="1"]{padding-inline-end:1.9em;text-overflow:ellipsis;}',
      '@media(max-width:38em){.federation-version-count{display:none;}',
      '.federation-copy-summary{display:block;box-sizing:border-box;max-width:100%;overflow-wrap:anywhere;background:var(--fed-osd-surface);border-inline-start:2px solid var(--fed-osd-accent);color:var(--fed-osd-text);border-radius:var(--fed-radius);padding:.55em .8em;margin:.4em 0 .8em;font-size:.86em;line-height:1.45;}',
      '.federation-copy-summary small{display:block;font-size:.95em;color:var(--fed-osd-text-muted);}}',
      '.selectVideoContainer>.federation-version-count{display:none;}',
      '.federation-source-tag{display:inline-flex;align-items:center;gap:.3em;vertical-align:middle;}',
      '.federation-source-tag svg{display:block;width:1em;height:1em;flex-shrink:0;opacity:.85;}',
      '.federation-download-ring svg{display:block;}',
      '.federation-editions{display:flex;flex-wrap:wrap;align-items:center;gap:.55em;padding-block:.75em;font-size:.94em;}',
      '.federation-editions a{border:1px solid var(--fed-osd-border);border-radius:var(--fed-radius-pill);padding:.45em .85em;background:var(--fed-osd-surface);color:var(--fed-osd-text);text-decoration:none;}',
      '.federation-editions a:focus-visible,.federation-editions a:hover{outline:2px solid var(--fed-osd-accent);outline-offset:2px;}',
      '.federation-doctor{line-height:1.45;margin:.5em 0 .9em;padding:.65em .9em;border-inline-start:2px solid var(--fed-osd-accent);background:var(--fed-osd-surface);color:var(--fed-osd-text);overflow-wrap:anywhere;}',
      '.federation-route{display:flex;align-items:stretch;gap:.4em;flex-wrap:wrap;margin:.5em 0 .8em;color:var(--fed-osd-text);font-variant-numeric:tabular-nums;}',
      '.federation-route-stop{flex:1 1 5em;min-width:0;display:flex;flex-direction:column;justify-content:center;gap:.24em;padding:.6em;border-radius:.55em;border:1px solid var(--fed-osd-border);background:var(--fed-osd-surface);overflow-wrap:anywhere;}',
      '.federation-route-stop small{font-size:.85em;line-height:1.3;}',
      '.federation-route-hop{align-self:center;color:var(--fed-osd-accent);}',
      '@media(max-width:38em){.federation-route{flex-direction:column;gap:.15em;}.federation-route-stop{flex:auto;flex-direction:row;justify-content:space-between;flex-wrap:wrap;}.federation-route-hop{transform:rotate(90deg);line-height:1;}}',
      '.federation-actionsheet-item{display:flex;align-items:center;min-height:3em;text-align:start;}',
      '.federation-action-icon{display:flex;align-items:center;justify-content:center;flex:0 0 1.5em;width:1.5em;height:1.5em;margin-inline-end:1em;line-height:1;}',
      '.federation-action-icon svg{display:block;width:1.2em;height:1.2em;transform:none;}',
      '.federation-actionsheet-item:focus-visible{outline:2px solid var(--fed-accent-strong);outline-offset:-2px;}',
      '@media(forced-colors:active){.federation-badge-corner,.federation-server-label,#federation-loading-overlay,.federation-party-notice{background:Canvas;color:CanvasText;border:1px solid CanvasText;}',
      '.federation-ring-bg{fill:Canvas;stroke:CanvasText;}.federation-ring-fg{stroke:Highlight;}.federation-ring-text{fill:CanvasText;}}',

      // A single source strip. A thin accent underlines the current source.
      '.federation-origin-filter{display:flex;align-items:center;gap:.35em;box-sizing:border-box;min-width:0;width:100%;margin:0;padding-top:.35em;padding-bottom:.9em;overflow-x:auto;overscroll-behavior-x:contain;scrollbar-width:thin;scrollbar-color:var(--fed-border) transparent;font-family:var(--fed-font);}',
      '.federation-origin-filter[data-empty="1"]{display:none;}',
      '.federation-offline-note{flex:none;font-size:.86em;margin-inline-start:auto;padding-inline:.8em;color:var(--fed-text-muted);}',
      '.federation-origin-label{flex:none;margin-inline-end:.65em;font-size:.84em;font-weight:500;color:var(--fed-text-muted);}',
      '.federation-origin-tab{position:relative;flex:none;box-sizing:border-box;border:1px solid transparent;background:transparent;color:var(--fed-text-muted);font:inherit;font-size:.94em;line-height:1.35;max-width:min(24em,75vw);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;padding:.57em 1em;border-radius:.55em;cursor:pointer;}',
      '.federation-origin-tab:hover{background:var(--fed-hover);color:var(--fed-text);}',
      '.federation-origin-tab[aria-selected="true"]{font-weight:600;color:var(--fed-text);background:var(--fed-hover);border-color:var(--fed-border);}',
      '.federation-origin-tab[aria-selected="true"]::after{content:"";position:absolute;bottom:0;inset-inline:26%;height:2px;border-radius:var(--fed-radius-pill);background:var(--fed-accent-strong);}',
      '.federation-origin-tab:focus-visible{outline:2px solid var(--fed-text);outline-offset:1px;}',
      '@media(max-width:38em){.federation-origin-label{display:none;}.federation-origin-tab{padding:.65em .8em;min-height:2.85em;}.federation-origin-filter{gap:.2em;padding-bottom:.7em;}}',
      '@media(forced-colors:active){.federation-origin-tab[aria-selected="true"]{border-color:Highlight;text-decoration:underline;}.federation-origin-tab:focus-visible{outline-color:CanvasText;}}',
      '.card.federation-origin-hidden,.listItem.federation-origin-hidden{display:none!important;}',
      '.federation-origin-empty{display:none;padding:1.4em .2em;opacity:.7;}',
      '.federation-origin-empty[data-show="1"]{display:block;}',

      // Download/Hide entries injected into the native "..." action sheet
      // (.actionSheetMenuItem) - no rules of our own needed beyond a disabled
      // look while busy, since every other visual (icon, label, hover, focus)
      // already comes from that class.
      '.federation-actionsheet-item[data-fed-state="busy"]{opacity:.65;pointer-events:none;}',

      // Friends' favorites rows on the Favorites tab: a sideways-scrolling row
      // of plain cards under jellyfin-web's own section heading.
      '.federation-favorites-row{display:flex;gap:clamp(.75em,1.3vw,1.25em);overflow-x:auto;overscroll-behavior-x:contain;scroll-snap-type:x proximity;scroll-padding-inline:1.5em;scrollbar-width:thin;scrollbar-color:var(--fed-border) transparent;padding-top:.3em;padding-bottom:1.2em;}',
      '.federation-fav-card{flex:0 0 auto;display:flex;flex-direction:column;gap:.25em;color:var(--fed-text);text-decoration:none;scroll-snap-align:start;border-radius:var(--fed-radius);}',
      '.federation-fav-portrait{width:clamp(7.5em,14vw,11em);}',
      '.federation-fav-backdrop{width:clamp(13em,24vw,19em);}',
      '.federation-fav-square{width:clamp(8.5em,15vw,12em);}',
      '.federation-fav-art{display:block;position:relative;width:100%;margin-bottom:.25em;border-radius:max(.5em,var(--fed-radius));overflow:hidden;background:var(--fed-placeholder);}',
      '.federation-fav-portrait .federation-fav-art{aspect-ratio:2/3;}',
      '.federation-fav-backdrop .federation-fav-art{aspect-ratio:16/9;}',
      '.federation-fav-square .federation-fav-art{aspect-ratio:1/1;}',
      '.federation-fav-state{position:absolute;inset-block-start:.45em;inset-inline-end:.45em;background:var(--fed-osd-surface);color:var(--fed-osd-text);font-size:.8em;font-weight:600;border-radius:var(--fed-radius-pill);padding:.22em .6em;}',
      '.federation-fav-count{inset-inline-end:auto;inset-inline-start:.45em;}',
      '.federation-fav-progress{position:absolute;inset-inline:0;bottom:0;background:var(--fed-osd-surface);height:.35em;}',
      '.federation-fav-progress span{display:block;height:100%;background:var(--fed-osd-accent);}',
      '.federation-fav-art img{display:block;width:100%;height:100%;object-fit:cover;}',
      '.federation-fav-noart{position:absolute;inset:0;display:flex;align-items:center;justify-content:center;text-align:center;padding:.6em;opacity:.75;font-size:.9em;}',
      '.federation-fav-title,.federation-fav-sub{display:block;text-align:center;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}',
      '.federation-fav-title{font-size:.97em;font-weight:500;line-height:1.35;}',
      '.federation-fav-sub{color:var(--fed-text-muted);font-size:.88em;}',
      '@media(forced-colors:active){.federation-fav-progress span{background:Highlight;forced-color-adjust:none;}.federation-fav-state{border:1px solid CanvasText;}}',
      '.federation-fav-card:hover .federation-fav-art,.federation-fav-card:focus-visible .federation-fav-art{outline:2px solid var(--fed-text);outline-offset:-2px;}',
      '.federation-fav-card:focus-visible{outline:none;}',

      // Watch-party status line (bottom centre, solid colours), painted like
      // the theme's own toast notifications.
      '.federation-party-notice{position:fixed;left:50%;bottom:5em;transform:translateX(-50%);max-width:min(32em,calc(100vw - 2em));box-sizing:border-box;padding:.8em 1.2em;border-radius:var(--fed-radius);background:var(--fed-toast-surface);color:var(--fed-toast-text);font-family:var(--fed-font);box-shadow:var(--fed-shadow);z-index:100000;opacity:0;pointer-events:none;transition:opacity .2s;}',
      '.federation-party-notice[data-show="1"]{opacity:1;}',
      '@media(prefers-reduced-motion:reduce){.federation-party-notice{transition:none;}}',

      // Adaptive web player (federation-adaptive.js): its control bar and
      // notice sit over video like the player chip.
      '.federation-adaptive-surface{background:var(--fed-stage);}',
      '.federation-adaptive-bar,.federation-adaptive-notice{background:var(--fed-osd-surface);color:var(--fed-osd-text);border:1px solid var(--fed-osd-border);border-radius:var(--fed-radius);font-family:var(--fed-font);}',
      '.federation-adaptive-bar .emby-button{margin:0;}',
      '.federation-adaptive-bar select{max-width:min(16em,100%);min-width:0;}',
      '.federation-adaptive-bar[data-idle="1"]:not(:focus-within):not(:hover){opacity:0;pointer-events:none;}',
      '.federation-adaptive-once{max-height:calc(100% - 6rem);overflow:auto;}',
      '.federation-adaptive-once select{min-height:2.5em;min-width:min(8.5em,100%);text-overflow:ellipsis;padding-inline:.45em;background-color:var(--fed-osd-surface);color:var(--fed-osd-text);border:1px solid var(--fed-osd-border);border-radius:var(--fed-radius);}',
      '.federation-adaptive-once label{display:flex;gap:.4em;align-items:center;min-height:2.5em;cursor:pointer;}',
      '@media(max-width:55em){.federation-adaptive-once .emby-button{min-width:0;padding:.7em .6em;}.federation-adaptive-once select{flex:1 1 auto;}}',
      '@media(max-height:25em){.federation-adaptive-once{font-size:.92em;}.federation-adaptive-once #federation-stream-info{padding-top:.45em;}.federation-adaptive-once #federation-stream-info p{margin-top:.25em;}}',
      '.federation-stream-info[aria-expanded="true"]{outline:2px solid currentColor;outline-offset:-2px;}',
      '#federation-stream-info{box-sizing:border-box;flex:1 0 100%;min-width:0;text-align:start;border-top:1px solid var(--fed-osd-border);padding:.75em .4em .25em;}',
      '#federation-stream-info dl{display:flex;gap:1em;flex-wrap:wrap;margin:0;font-variant-numeric:tabular-nums;}',
      '#federation-stream-info dl div{flex:1 1 auto;}',
      '#federation-stream-info dt{font-size:.88em;color:var(--fed-osd-text-muted);}',
      '#federation-stream-info dd{font-size:1.18em;font-weight:600;line-height:1.5;margin:0;white-space:nowrap;}',
      '#federation-stream-info p{line-height:1.4;overflow-wrap:anywhere;margin:.65em 0 0;}',

      // "Download to this server" destination picker (solid colours). The
      // box is a jellyfin-web dialog (dialog formDialog, formDialogHeader,
      // emby-input, emby-button raised / button-submit), so the theme draws
      // its frame, header, field and buttons; these rules only lay it out
      // and fill in what a theme may leave unset.
      '.federation-dest-backdrop{position:fixed;inset:0;background:var(--fed-overlay-scrim);z-index:100001;display:flex;align-items:center;justify-content:center;padding:1em;box-sizing:border-box;}',
      '.federation-dest{width:min(30em,100%);max-height:calc(100vh - 2em);overflow:auto;display:flex;flex-direction:column;position:relative;background-color:var(--fed-surface-raised);color:var(--fed-text);font-family:var(--fed-font);}',
      '.federation-dest-header{padding:.9em 1.3em;}',
      '.federation-dest h3{margin:0;font-size:1.2em;font-weight:500;}',
      '.federation-dest-body{padding:.8em 1.3em 1.2em;}',
      '.federation-dest label{display:flex;gap:.7em;align-items:flex-start;padding:.5em .4em;border-radius:var(--fed-radius);cursor:pointer;}',
      '.federation-dest label:hover{background:var(--fed-hover);}',
      '.federation-dest input[type=radio],.federation-dest input[type=checkbox]{margin:.2em 0 0;width:1.1em;height:1.1em;flex-shrink:0;accent-color:var(--fed-accent);}',
      '.federation-dest label>span{flex:1;min-width:0;}',
      '.federation-dest-path{display:block;opacity:.7;font-size:.85em;word-break:break-all;}',
      '.federation-dest .federation-dest-new{margin-top:.45em;font-size:1em;}',
      '.federation-dest-remember{margin-top:.4em;}',
      '.federation-dest-error{color:var(--fed-danger-text);min-height:1.2em;margin:.4em 0 0;font-size:.9em;}',
      '.federation-dest-actions{display:flex;flex-wrap:wrap;justify-content:flex-end;gap:.6em;margin-top:.8em;}',
      '.federation-dest-actions .emby-button{margin:0;}',
      '.federation-dest-actions .emby-button:focus-visible{box-shadow:0 0 0 2px var(--fed-accent-strong);}'
    ].join('');
    document.head.appendChild(style);
  }

  function federationFetch(path, options) {
    var base = window.location.origin;
    try {
      if (window.ApiClient && typeof window.ApiClient.serverAddress === 'function') {
        base = window.ApiClient.serverAddress().replace(/\/+$/, '');
      } else {
        var webAt = window.location.pathname.toLowerCase().indexOf('/web');
        if (webAt >= 0) { base += window.location.pathname.substring(0, webAt); }
      }
    } catch (e) { /* use the current server */ }
    options = options || {};
    options.headers = options.headers || {};
    var token = getToken();
    if (token) { options.headers['Authorization'] = 'MediaBrowser Token="' + encodeURIComponent(token) + '"'; }
    return fetch(base + path, options);
  }

  function normalizeId(id) {
    return (id || '').replace(/-/g, '').toLowerCase();
  }

  // id -> source server name ('' when unknown). A map rather than a set so the
  // badge can name the server instead of just asserting "not local".
  var federatedIds = new Map();
  var unavailableIds = new Set();
  var currentUserIsAdmin = false;
  var useJellyfinLayout = false;
  var showFederatedCloudBadges = false;
  var clientSettingsLoaded = false;

  // This script runs for ordinary viewers too. Resolve elevation once before
  // enabling admin-only polling/actions, otherwise every non-admin browser
  // sends a forbidden /Downloads request every three seconds indefinitely.
  function resolveAdminState() {
    var epoch = sessionEpoch;
    function apply(user) {
      if (epoch !== sessionEpoch || sessionToken !== (getToken() || '')) { return; }
      currentUserIsAdmin = !!(user && user.Policy && user.Policy.IsAdministrator);
    }

    // On a fresh page load this runs before jellyfin-web has made ApiClient (the
    // stored session is already there). Ask the server directly then; otherwise
    // an administrator stayed an ordinary viewer until the page was reloaded.
    function askServer() {
      if (!getToken()) {
        apply(null);
        return Promise.resolve();
      }

      return federationFetch('/Users/Me', { credentials: 'same-origin' })
        .then(function (res) { return res.ok ? res.json() : null; })
        .then(apply)
        .catch(function () { /* a viewer remains non-admin */ });
    }

    try {
      if (window.ApiClient && typeof window.ApiClient.getCurrentUser === 'function') {
        return Promise.resolve(window.ApiClient.getCurrentUser()).then(apply).catch(askServer);
      }
    } catch (e) { /* ask the server */ }

    return askServer();
  }

  // Concurrent polls share a single request. A timed-out response must
  // never replace a newer catalog, even if a browser ignores cancellation.
  var catalogRequest = null;
  var catalogEventTimer = null;
  var catalogRefreshDue = false;
  // Keep the validator only in memory, alongside the accepted representation.
  var catalogTag = '';
  var catalogNames = [];
  var lastCatalogAt = 0;
  function cancelCatalog() {
    var request = catalogRequest;
    catalogRequest = null;
    if (request) {
      clearTimeout(request.timer);
      if (request.controller) { request.controller.abort(); }
    }
  }

  function refreshFederatedIds() {
    if (catalogRequest) { return catalogRequest.done; }
    var token = getToken() || '';
    if (token !== sessionToken) { return Promise.resolve(); }
    // A periodic poll may beat the event timer. Consume only changes
    // already known when this request starts.
    if (catalogRefreshDue) {
      clearTimeout(catalogEventTimer);
      catalogEventTimer = null;
      catalogRefreshDue = false;
      friendLatest.next = 0;
    }
    var request = catalogRequest = {
      controller: window.AbortController ? new window.AbortController() : null
    };
    request.timer = setTimeout(function () {
      if (catalogRequest === request) {
        cancelCatalog();
        schedulePendingCatalog();
      }
    }, 25000);
    var options = { credentials: 'same-origin', cache: 'no-store' };
    if (request.controller) { options.signal = request.controller.signal; }
    if (catalogLoaded && catalogTag) { options.headers = { 'If-None-Match': catalogTag }; }
    request.done = federationFetch('/Plugins/Federation/ClientCatalog?compact=true', options)
      .then(function (res) {
        if (res.status === 304 && catalogRequest === request && token === (getToken() || '') && catalogTag) {
          lastCatalogAt = Date.now();
          return null;
        }
        if (!res.ok) { throw new Error('Catalog unavailable'); }
        request.tag = res.headers && res.headers.get ? res.headers.get('ETag') : '';
        return res.json();
      })
      .then(function (catalog) {
        if (catalogRequest !== request || token !== (getToken() || '')) { return; }
        if (!catalog || (catalog.unavailableIds !== undefined && !Array.isArray(catalog.unavailableIds))) { return; }
        var next = new Map();
        var names = new Set();
        var offline = new Set();
        if (catalog.groups !== undefined) {
          // A truncated response must not replace a working map or its validator.
          if (!Array.isArray(catalog.groups) || !Number.isSafeInteger(catalog.idCount)
              || !Array.isArray(catalog.unavailableIds)) { return; }
          var validId = /^[a-f0-9]{32}$/;
          for (var group of catalog.groups) {
            if (!group || typeof group.label !== 'string' || !Array.isArray(group.ids) || !group.ids.length) { return; }
            names.add(group.label.trim() || ORIGIN_OTHER);
            for (var id of group.ids) {
              if (typeof id !== 'string' || !validId.test(id) || next.has(id)) { return; }
              next.set(id, group.label);
            }
          }
          for (var missing of catalog.unavailableIds) {
            if (typeof missing !== 'string' || !validId.test(missing) || next.has(missing) || offline.has(missing)) { return; }
            offline.add(missing);
          }
          if (next.size + offline.size !== catalog.idCount) { return; }
        } else {
          // Older servers ignore the optional query and return a map or ID list.
          var data = catalog.items;
          if (!data || typeof data !== 'object') { return; }
          if (Array.isArray(data)) {
            data.forEach(function (id) { next.set(normalizeId(id), ''); });
          } else {
            Object.keys(data).forEach(function (id) {
              if (typeof data[id] !== 'string') { throw new Error('Invalid source label'); }
              next.set(normalizeId(id), data[id]);
            });
          }
          offline = new Set((catalog.unavailableIds || []).map(normalizeId));
          next.forEach(function (name) { names.add(name.trim() || ORIGIN_OTHER); });
        }
        var sortedNames = Array.from(names).sort(function (a, b) { return a.localeCompare(b); });
        lastCatalogAt = Date.now();
        allCardsDirty = true;
        federatedIds = next;
        unavailableIds = offline;
        catalogNames = sortedNames;
        hasDirectFriends = catalog.hasFriends === true;
        hasFlex = catalog.hasFlex === true;
        var offlineCount = Number.isSafeInteger(catalog.offlineSources) && catalog.offlineSources > 0 ? catalog.offlineSources : 0;
        recentImports = catalog.recentImports === true && (hasDirectFriends || hasFlex);
        if (offlineCount !== offlineSources || !recentImports) { clearFriendRows(friendLatest); }
        offlineSources = offlineCount;
        catalogTag = /^W\/"[0-9a-f]{32}"$/.test(request.tag) ? request.tag : '';
        catalogLoaded = true;
        rememberFriendNames();
        scheduleScan();
      })
      .catch(function () {
        // Keep the last good reply until the next refresh.
      })
      .then(function () {
        if (catalogRequest === request) {
          clearTimeout(request.timer);
          catalogRequest = null;
          schedulePendingCatalog();
        }
      });
    return request.done;
  }

  var watchedClients = new WeakSet();
  function queueCatalogRefresh() {
    if (!getToken()) { return; }
    catalogRefreshDue = true;
    schedulePendingCatalog();
  }

  // Library events may arrive in bursts during an import. A reply already
  // in flight can predate the change. Keep a single follow-up pending, even
  // across a timeout or a background tab returning to the foreground.
  function schedulePendingCatalog() {
    if (!catalogRefreshDue || catalogRequest || catalogEventTimer || document.hidden) { return; }
    var epoch = sessionEpoch;
    catalogEventTimer = setTimeout(function () {
      if (epoch !== sessionEpoch) { return; }
      catalogEventTimer = null;
      if (catalogRefreshDue && !document.hidden && getToken()) { refreshFederatedIds(); }
    }, 500);
  }

  function watchLibraryChanges() {
    var api = window.ApiClient;
    if (!api || typeof api.subscribe !== 'function' || watchedClients.has(api)) { return; }
    watchedClients.add(api);
    try {
      api.subscribe(['LibraryChanged'], function () {
        if (window.ApiClient === api) { queueCatalogRefresh(); }
      });
    } catch (e) { /* Older clients still get regular polls. */ }
  }

  // Simple loading bar shown while a federated title is still starting (see the
  // "Loading bar" section below). Switchable by the server's LoadingOverlay setting.
  var loadingOverlayEnabled = true;

  // "Playing from <server>" chip (see the section below). Switchable by the
  // server's ShowPlaybackServerLabel setting; a viewer can also opt out in this
  // browser with localStorage.federationServerLabelDisabled = '1'.
  var playbackServerLabelEnabled = true;

  function serverLabelAllowed() {
    if (!playbackServerLabelEnabled) {
      return false;
    }

    try {
      return window.localStorage.getItem('federationServerLabelDisabled') !== '1';
    } catch (e) {
      return true;
    }
  }

  function refreshClientSettings() {
    var epoch = sessionEpoch;
    function current() { return epoch === sessionEpoch && sessionToken === (getToken() || ''); }
    return federationFetch('/Plugins/Federation/ClientSettings', { credentials: 'same-origin', cache: 'no-store' })
      .then(function (res) { if (!res.ok) { throw new Error('Settings unavailable'); } return res.json(); })
      .then(function (settings) {
        if (!current()) { return; }
        var wasLoaded = clientSettingsLoaded;
        var previousValue = showFederatedCloudBadges;
        var layoutChanged = useJellyfinLayout !== (settings.useJellyfinLayout === true);
        if (layoutChanged && settings.useJellyfinLayout) {
          // A hidden source tab must never narrow the standard Jellyfin list.
          var reset = getOriginFilter() !== 'all';
          setOriginFilter('all');
          useJellyfinLayout = true;
          if (reset && sessionToken) { reloadLibraryItems(); }
          [friendLatest, friendPopular, friendFavorites].forEach(clearFriendRows);
          document.querySelectorAll('.federation-source-tag,.federation-origin-filter').forEach(function (el) { el.remove(); });
        } else {
          useJellyfinLayout = settings.useJellyfinLayout === true;
        }
        showFederatedCloudBadges = !useJellyfinLayout && settings.showFederatedCloudBadges === true;
        loadingOverlayEnabled = !useJellyfinLayout && settings.loadingOverlay !== false;
        playbackServerLabelEnabled = !useJellyfinLayout && settings.playbackServerLabel !== false;
        if (!loadingOverlayEnabled) { stopLoadingOverlay(); }
        if (!playbackServerLabelEnabled) {
          hideServerLabel();
        }

        clientSettingsLoaded = true;

        if (layoutChanged || (wasLoaded && previousValue !== showFederatedCloudBadges)) {
          allCardsDirty = true;
          scheduleScan();
        }
      })
      .catch(function () {
        if (!current()) { return; }
        // Keep the last good settings when a refresh fails.
        if (!clientSettingsLoaded) { showFederatedCloudBadges = false; }
      })
      .then(function () { if (current()) { clientSettingsLoaded = true; } });
  }

  // ids of this server's own local items currently excluded from sharing with
  // every friend (Configuration/FederationPluginController.cs's
  // "Outgoing sharing" region) - the opposite direction from federatedIds
  // above, so the corner badge and detail-page action can tell an admin apart
  // "this plays from elsewhere" from "this plays here but I've stopped
  // sharing it out".
  var sharingDisabledIds = new Set();

  function refreshSharingDisabledIds() {
    if (!currentUserIsAdmin) {
      return;
    }

    var epoch = sessionEpoch;
    federationFetch('/Plugins/Federation/Sharing/DisabledIds', { credentials: 'same-origin' })
      .then(function (res) { return res.ok ? res.json() : []; })
      .then(function (ids) {
        var next = new Set();
        (ids || []).forEach(function (id) { next.add(normalizeId(id)); });
        if (epoch !== sessionEpoch || !currentUserIsAdmin) { return; }
        if (next.size === sharingDisabledIds.size && Array.from(next).every(function (id) { return sharingDisabledIds.has(id); })) { return; }
        sharingDisabledIds = next;
        allCardsDirty = true;
        scheduleScan();
      })
      .catch(function () {
        // Leave the previous set in place; try again on the next interval.
      });
  }

  // Jellyfin can recycle the element for a different item or replace its
  // artwork without replacing the outer card. Reconcile only that card.
  function badgeCard(el, id) {
    var isFederated = !!id && federatedIds.has(id);
    // A federated item can never itself be re-shared onward (see
    // FederationPeerAccessService's remarks on the non-transitive guarantee),
    // so the two badges are mutually exclusive - no need to pick between them
    // on the same card.
    var isSharingDisabled = !isFederated && !!id && sharingDisabledIds.has(id);
    var kind = isFederated && showFederatedCloudBadges ? 'cloud:' + federatedIds.get(id)
      : isSharingDisabled ? 'private' : '';
    var old = el.__fedCard;
    if (!old || old.id !== id || old.kind !== kind) {
      if (old || el.hasAttribute('data-federation-badge')) {
        el.querySelectorAll('.federation-badge-corner,.federation-download-ring').forEach(function (node) { node.remove(); });
      }
      el.__fedCard = { id: id, kind: kind };
    } else if (!kind) {
      if (isFederated || activeDownloadsByItem.size) { updateDownloadRing(el, id); }
      return;
    }

    if (isFederated && !showFederatedCloudBadges) {
      el.setAttribute('data-federation-badge', '0');
      updateDownloadRing(el, id);
      return;
    }

    if (!isFederated && !isSharingDisabled) {
      // Neither (or not known yet) - skip this element for good so we don't
      // keep re-checking it on every scan.
      el.setAttribute('data-federation-badge', '0');
      return;
    }

    var anchor = el.querySelector('.cardImageContainer, .listItemImage') || el;
    var existing = el.querySelector('.federation-badge-corner');
    if (existing && existing.parentNode !== anchor) { existing.remove(); existing = null; }
    if (!existing) {
      // Anchor to the artwork, not the outer card. Card footers vary in height
      // across poster, landscape and list layouts; positioning against them is
      // what made the cloud visibly drift away from the image.
      if (window.getComputedStyle(anchor).position === 'static') {
        anchor.style.position = 'relative';
      }

      var badge = document.createElement('div');
      badge.className = 'federation-badge-corner';
      if (isFederated) {
        var srv = federatedIds.get(id);
        badge.title = srv ? ('Streamed from ' + srv) : 'Streamed from another server';
        badge.innerHTML = ICON_SVG;
      } else {
        badge.title = 'Not shared with any friend';
        badge.innerHTML = EYE_OFF_SVG;
      }

      anchor.appendChild(badge);
    }

    el.setAttribute('data-federation-badge', '1');
    if (isFederated) {
      updateDownloadRing(el, id);
    }
  }

  // -------------------------------------------------------------------------
  // Download progress ring
  //
  // A circular progress ring drawn centered over an item's existing cover art
  // (the federated item already has real artwork - it's synced with full
  // metadata, only its Path is a remote URL - so there's no separate "add to
  // Jellyfin with cover art" step needed here, just an overlay on the card/
  // poster that's already showing it) for every card matching an in-progress
  // download, wherever that card currently appears (grid, search, home rows,
  // the detail page's own poster) - not just the item whose detail page
  // happens to be open, which is why this polls independently of
  // pollDownloadProgress's own per-item loop.
  var GUID_RE = /[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}/i;

  // localItemId (normalized) -> download record, active downloads only.
  var activeDownloadsByItem = new Map();

  function formatSpeed(bytesPerSecond) {
    var n = Number(bytesPerSecond) || 0;
    if (n <= 0) {
      return '0 KB/s';
    }

    var mbPerSec = n / (1024 * 1024);
    if (mbPerSec >= 0.1) {
      return mbPerSec.toFixed(1) + ' MB/s';
    }

    return Math.round(n / 1024) + ' KB/s';
  }

  function ringSvg(pct, sizePx) {
    var clamped = Math.max(0, Math.min(100, pct || 0));
    return '<svg viewBox="0 0 36 36" width="' + sizePx + '" height="' + sizePx + '">'
      + '<circle cx="18" cy="18" r="16" class="federation-ring-bg"></circle>'
      + '<circle cx="18" cy="18" r="15.9155" class="federation-ring-fg" stroke-dasharray="' + clamped + ' 100" transform="rotate(-90 18 18)"></circle>'
      + '<text x="18" y="20.5" text-anchor="middle" class="federation-ring-text">' + Math.round(clamped) + '%</text>'
      + '</svg>';
  }

  function applyDownloadRing(container, pct, sizePx) {
    if (window.getComputedStyle(container).position === 'static') {
      container.style.position = 'relative';
    }

    var ring = container.querySelector(':scope > .federation-download-ring');
    if (!ring) {
      ring = document.createElement('div');
      ring.className = 'federation-download-ring';
      container.appendChild(ring);
    }

    // Rewriting the ring is a DOM mutation, which the body-wide observer turns
    // into another scan; only touch it when the shown value actually changed.
    var shown = Math.round(pct) + '|' + sizePx;
    if (ring.getAttribute('data-ring-state') === shown) {
      return;
    }

    ring.setAttribute('data-ring-state', shown);
    ring.innerHTML = ringSvg(pct, sizePx);
  }

  function removeDownloadRing(container) {
    var ring = container.querySelector(':scope > .federation-download-ring');
    if (ring) {
      ring.remove();
    }
  }

  // Applies/removes the ring on one grid/list card, from whatever is
  // currently known (either the periodic list poll below, or a live percent
  // passed straight from the detail page's own per-item poll).
  function updateDownloadRing(el, id, pctOverride) {
    var anchor = el.querySelector('.cardImageContainer, .listItemImage') || el;
    if (typeof pctOverride === 'number') {
      applyDownloadRing(anchor, pctOverride, 46);
      return;
    }

    var dl = activeDownloadsByItem.get(id);
    if (dl) {
      applyDownloadRing(anchor, dl.percentComplete, 46);
    } else {
      removeDownloadRing(anchor);
    }
  }

  // Only a changed transfer list needs to revisit existing rings. New and
  // recycled cards pick up the latest progress when their artwork arrives.
  function refreshDownloadRingsOnCards() {
    if (document.visibilityState === 'hidden') { allCardsDirty = true; return; }
    document.querySelectorAll(CARD_SELECTOR).forEach(function (el) {
      var id = normalizeId(el.getAttribute('data-id'));
      if (federatedIds.has(id) || activeDownloadsByItem.has(id)) { updateDownloadRing(el, id); }
    });
  }

  var DETAIL_POSTER_SELECTORS = [
    '.detailImageContainer .cardImageContainer',
    '.detailImageContainer img',
    '.itemDetailImage',
    '.detailPagePrimaryContainer .cardImageContainer',
    '.detailPageImageContainer .cardImageContainer',
    '.detailPageImageContainer'
  ];

  function findDetailPoster() {
    var scope = detailScope();
    for (var i = 0; i < DETAIL_POSTER_SELECTORS.length; i++) {
      var el = scope.querySelector(DETAIL_POSTER_SELECTORS[i]);
      if (el) {
        return el;
      }
    }

    return null;
  }

  // Called two ways: with no args, from the periodic list poll/scan cycle
  // (looks up whatever item the current URL is for); with (itemId, pct),
  // directly from pollDownloadProgress's own tighter per-item loop, which
  // already knows the exact percent without waiting for the next list poll.
  function updateDetailPageRing(itemId, pct) {
    var match = location.href.match(GUID_RE);
    if (!match) {
      return;
    }

    var poster = findDetailPoster();
    if (!poster) {
      return;
    }

    if (typeof pct === 'number') {
      if (normalizeId(match[0]) !== normalizeId(itemId)) {
        return;
      }

      applyDownloadRing(poster, pct, 96);
      return;
    }

    var dl = activeDownloadsByItem.get(normalizeId(match[0]));
    if (dl) {
      applyDownloadRing(poster, dl.percentComplete, 96);
    } else {
      removeDownloadRing(poster);
    }
  }

  // Dashboard transfers have their own polling. In the browsing UI we
  // only need frequent list updates while an admin has active transfers.
  var listRequest = null;
  var nextDownloadCheck = 0;
  function refreshDownloadsList(initial) {
    if (!currentUserIsAdmin || listRequest || Date.now() < nextDownloadCheck
        || document.querySelector('#federationConfigPage:not(.hide)')
        || (!initial && document.hidden)) { return; }
    var epoch = sessionEpoch;
    var token = getToken();
    if (!token || token !== sessionToken) { return; }
    var request = listRequest = new AbortController();
    var timeout = setTimeout(function () { request.abort(); }, 15000);
    return federationFetch('/Plugins/Federation/Downloads', {
      credentials: 'same-origin', signal: request.signal
    })
      .then(function (res) { return res.ok ? res.json() : null; })
      .then(function (list) {
        if (request !== listRequest || epoch !== sessionEpoch || token !== getToken()) { return; }
        if (!Array.isArray(list)) { nextDownloadCheck = Date.now() + 15000; return; }
        var next = new Map();
        list.forEach(function (d) {
          if (!d.isComplete && d.localItemId) {
            next.set(normalizeId(d.localItemId), d);
            pollDownloadProgress(d.localItemId, d.operationId, null);
          }
        });

        nextDownloadCheck = next.size ? 0 : Date.now() + 60000;
        var refreshRings = next.size || activeDownloadsByItem.size;
        activeDownloadsByItem = next;
        if (refreshRings) { refreshDownloadRingsOnCards(); }
        updateDetailPageRing();
      })
      .catch(function () {
        if (request === listRequest) { nextDownloadCheck = Date.now() + 15000; }
      })
      .finally(function () {
        clearTimeout(timeout);
        if (request === listRequest) { listRequest = null; }
      });
  }

  // Same token-resolution strategy as the admin config page: prefer the SPA's
  // own ApiClient (works for whoever is actually logged in), fall back to the
  // credentials Jellyfin's web client keeps in localStorage for this origin.
  function getToken() {
    try {
      // An available client is authoritative even when it reports sign-out.
      // Consult saved credentials only during startup, before the client exists.
      if (window.ApiClient && typeof window.ApiClient.accessToken === 'function') {
        return window.ApiClient.accessToken() || null;
      }
      var base = window.location.origin;
      var api = window.ApiClient;
      if (api && typeof api.serverAddress === 'function') {
        base = api.serverAddress();
      } else {
        var webAt = window.location.pathname.toLowerCase().indexOf('/web');
        if (webAt >= 0) { base += window.location.pathname.substring(0, webAt); }
      }
      var target = new URL(base);
      var servers = JSON.parse(localStorage.getItem('jellyfin_credentials') || '{}').Servers || [];
      var match = null;
      for (var i = 0; i < servers.length; i++) {
        var s = servers[i];
        if (!s || !s.AccessToken) { continue; }
        var addresses = [s.Url, s.ManualAddress, s.LocalAddress, s.RemoteAddress];
        for (var a = 0; a < addresses.length; a++) {
          if (!addresses[a]) { continue; }
          var candidate;
          try { candidate = new URL(addresses[a]); } catch (e) { continue; }
          if (candidate.origin === target.origin && !candidate.username && !candidate.password
              && candidate.pathname.replace(/\/+$/, '') === target.pathname.replace(/\/+$/, '')) {
            if (match && match !== s.AccessToken) { return null; }
            match = s.AccessToken;
          }
        }
      }
      return match;
    } catch (e) { return null; }
  }

  // A floating bottom-of-screen toast used to live here for download
  // progress/completion. Removed per feedback: it read as this script
  // editing jellyfin-web's own chrome, which wasn't wanted. Progress is
  // already visible via the button state next to the native action buttons,
  // the progress ring on the cover art, and the Downloads section on the
  // settings page - these are now no-ops so every existing call site doesn't
  // need to change.
  function showToast() { /* intentionally no-op - see comment above */ }

  function hideToastAfter() { /* intentionally no-op - see comment above */ }

  // Persists in-flight downloads (itemId -> {operationId, itemName,
  // startedAt}) so a page refresh or navigating away mid-download doesn't
  // lose track of it - reloading the item's detail page (or just reloading
  // the current page, via resumeActiveDownloads at startup) picks the poll
  // back up and restores the button/ring state instead of silently going
  // quiet, which otherwise looks identical to "did this actually start?".
  var ACTIVE_DOWNLOADS_KEY = 'federationActiveDownloads';

  function loadActiveDownloads() {
    try {
      var raw = JSON.parse(localStorage.getItem(ACTIVE_DOWNLOADS_KEY) || '{}');
      return raw && typeof raw === 'object' ? raw : {};
    } catch (e) {
      return {};
    }
  }

  function saveActiveDownloads(map) {
    try {
      localStorage.setItem(ACTIVE_DOWNLOADS_KEY, JSON.stringify(map));
    } catch (e) { /* localStorage unavailable - download still works this session */ }
  }

  function setActiveDownload(itemId, operationId, itemName) {
    var map = loadActiveDownloads();
    map[itemId] = { operationId: operationId, itemName: itemName || '', startedAt: Date.now() };
    saveActiveDownloads(map);
  }

  function clearActiveDownload(itemId) {
    var map = loadActiveDownloads();
    delete map[itemId];
    saveActiveDownloads(map);
  }

  // Only one poll loop per operation, even if badgeDetailPage() re-runs (it
  // runs on every scan) and tries to resume the same in-progress download
  // again while it's already being polled.
  var pollingOperations = {};

  function pollDownloadProgress(itemId, operationId, button) {
    if (pollingOperations[operationId]) {
      return;
    }

    pollingOperations[operationId] = true;

    // Consecutive failed polls (server error or network). A transient one is
    // retried with a growing delay; past the cap the poll stops and a later scan
    // may resume it, rather than leaving the operation marked as polled forever.
    var failures = 0;
    var retryOrStop = function () {
      failures += 1;
      if (failures > 8) {
        delete pollingOperations[operationId];
        return;
      }

      setTimeout(poll, Math.min(3000 * failures, 15000));
    };

    var poll = function () {
      var token = getToken();
      federationFetch('/Plugins/Federation/Download/Progress/' + operationId, {
        credentials: 'same-origin',
        headers: token ? { 'Authorization': 'MediaBrowser Token="' + encodeURIComponent(token) + '"' } : {}
      })
        .then(function (res) {
          if (res.status === 404) {
            delete pollingOperations[operationId];
            clearActiveDownload(itemId);
            return null;
          }

          return res.ok ? res.json() : { retry: true };
        })
        .then(function (data) {
          if (!data) {
            return;
          }

          if (data.retry === true) {
            retryOrStop();
            return;
          }

          failures = 0;

          // The button only exists for as long as the "..." action sheet it
          // was clicked from stays open (the sheet closes itself right after
          // any click inside it) - null once that's gone, same as the
          // resumeActiveDownloads() case, which never had a button to begin
          // with. setButtonState() and the two callers below already guard
          // against a null button; the poll keeps running regardless, since
          // updateDetailPageRing() below is what actually shows progress.
          var liveButton = button;

          if (!data.isComplete) {
            var pct = Math.round(data.percentComplete || 0);
            var speed = data.paused ? 'paused' : formatSpeed(data.bytesPerSecond);
            if (liveButton) {
              setButtonState(liveButton, 'busy', pct + '% ' + speed, data.paused ? (data.status || 'Paused') : 'Downloading to this server');
            }

            updateDetailPageRing(itemId, pct);
            setTimeout(poll, 1500);
            return;
          }

          delete pollingOperations[operationId];
          clearActiveDownload(itemId);
          activeDownloadsByItem.delete(normalizeId(itemId));
          refreshDownloadRingsOnCards();
          var finishedPoster = findDetailPoster();
          if (finishedPoster) {
            removeDownloadRing(finishedPoster);
          }

          if (data.success) {
            if (liveButton) {
              setButtonState(liveButton, 'done', 'Saved', 'A local copy now exists on this server');
            }
          } else {
            var cancelled = /cancel/i.test(data.status || '');
            if (liveButton) {
              setButtonState(liveButton, 'error', cancelled ? 'Download' : 'Download failed', data.status || 'Download failed');
            }
          }
        })
        .catch(retryOrStop);
    };

    poll();
  }

  function cancelDownload(button) {
    var operationId = button.getAttribute('data-operation-id');
    if (!operationId) {
      return;
    }

    setButtonState(button, 'busy', 'Cancelling', 'Cancelling download');

    var token = getToken();
    federationFetch('/Plugins/Federation/Download/Cancel/' + operationId, {
      method: 'POST',
      credentials: 'same-origin',
      headers: token ? { 'Authorization': 'MediaBrowser Token="' + encodeURIComponent(token) + '"' } : {}
    }).catch(function () { /* the next progress poll tick reconciles state regardless */ });
  }

  // Asks where a server download should go: each library with a folder of
  // its own, the separate Federation Downloads library, or a new folder. The
  // configured default is preselected; resolves null when cancelled.
  function chooseDownloadDestination() {
    return federationFetch('/Plugins/Federation/Download/Destinations', { credentials: 'same-origin' })
      .then(function (res) { return res.ok ? res.json() : { defaultDestination: 'auto', options: [] }; })
      .catch(function () { return { defaultDestination: 'auto', options: [] }; })
      .then(function (data) {
        return new Promise(function (resolve) {
          var current = data.defaultDestination || 'auto';
          var choices = [{ id: 'auto', name: 'Matching library', path: 'Movies for films, Shows for episodes' }]
            .concat((data.options || []).map(function (o) { return { id: o.id, name: o.name, path: o.path }; }))
            .concat([{ id: 'separate', name: 'Federation Downloads', path: 'A separate library, kept apart from your own titles' }]);
          var isNewFolder = current.indexOf('folder:') === 0;
          if (!isNewFolder && !choices.some(function (c) { return c.id === current; })) { current = 'auto'; }

          var backdrop = document.createElement('div');
          backdrop.className = 'federation-dest-backdrop';
          var box = document.createElement('div');
          // jellyfin-web's own dialog classes: the theme paints the frame.
          box.className = 'federation-dest focuscontainer dialog formDialog';
          box.setAttribute('role', 'dialog');
          box.setAttribute('aria-modal', 'true');
          box.setAttribute('aria-labelledby', 'federation-dest-title');
          var header = document.createElement('div');
          header.className = 'formDialogHeader federation-dest-header';
          var title = document.createElement('h3');
          title.className = 'formDialogHeaderTitle';
          title.id = 'federation-dest-title';
          title.textContent = 'Download to this server';
          header.appendChild(title);
          box.appendChild(header);
          var body = document.createElement('div');
          body.className = 'formDialogContent federation-dest-body';
          box.appendChild(body);

          function addChoice(id, name, sub) {
            var label = document.createElement('label');
            var radio = document.createElement('input');
            radio.type = 'radio';
            radio.name = 'federation-dest';
            radio.value = id;
            radio.checked = isNewFolder ? id === 'folder:' : id === current;
            var text = document.createElement('span');
            text.textContent = name;
            var path = document.createElement('span');
            path.className = 'federation-dest-path';
            path.textContent = sub || '';
            text.appendChild(path);
            label.appendChild(radio);
            label.appendChild(text);
            body.appendChild(label);
            return label;
          }

          choices.forEach(function (c) { addChoice(c.id, c.name, c.path); });
          var newLabel = addChoice('folder:', 'New folder', 'A name (made next to your Movies folder) or a full path. It becomes its own library.');
          var input = document.createElement('input');
          input.type = 'text';
          input.className = 'emby-input federation-dest-new';
          input.placeholder = 'e.g. From friends or /media/friends';
          input.value = isNewFolder ? current.substring('folder:'.length) : '';
          newLabel.querySelector('span').appendChild(input);
          input.addEventListener('focus', function () { newLabel.querySelector('input[type=radio]').checked = true; });

          var remember = document.createElement('label');
          remember.className = 'federation-dest-remember';
          var rememberBox = document.createElement('input');
          rememberBox.type = 'checkbox';
          var rememberText = document.createElement('span');
          rememberText.textContent = 'Use this for every download';
          remember.appendChild(rememberBox);
          remember.appendChild(rememberText);
          body.appendChild(remember);

          var error = document.createElement('div');
          error.className = 'federation-dest-error';
          error.setAttribute('role', 'alert');
          body.appendChild(error);

          var actions = document.createElement('div');
          actions.className = 'federation-dest-actions';
          var cancel = document.createElement('button');
          cancel.type = 'button';
          cancel.className = 'emby-button raised button-cancel';
          cancel.textContent = 'Cancel';
          var go = document.createElement('button');
          go.type = 'button';
          go.className = 'emby-button raised button-submit federation-dest-go';
          go.textContent = 'Download';
          actions.appendChild(cancel);
          actions.appendChild(go);
          body.appendChild(actions);
          backdrop.appendChild(box);
          document.body.appendChild(backdrop);

          function close(value) {
            document.removeEventListener('keydown', onKey, true);
            if (backdrop.parentNode) { backdrop.parentNode.removeChild(backdrop); }
            resolve(value);
          }

          function onKey(e) {
            if (e.key === 'Escape') { e.stopPropagation(); close(null); }
          }

          document.addEventListener('keydown', onKey, true);
          backdrop.addEventListener('click', function (e) { if (e.target === backdrop) { close(null); } });
          cancel.addEventListener('click', function () { close(null); });
          go.addEventListener('click', function () {
            var picked = box.querySelector('input[name="federation-dest"]:checked');
            var value = picked ? picked.value : 'auto';
            if (value === 'folder:') {
              var folder = input.value.trim();
              if (!folder) { error.textContent = 'Type a folder name or path.'; input.focus(); return; }
              value = 'folder:' + folder;
            }

            if (!rememberBox.checked) { close(value); return; }
            go.disabled = true;
            federationFetch('/Plugins/Federation/Settings/DownloadDestination', {
              method: 'POST',
              credentials: 'same-origin',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ Destination: value })
            })
              .then(function (res) { return res.json().then(function (body) { return { ok: res.ok, body: body }; }); })
              .then(function (r) {
                if (!r.ok) { go.disabled = false; error.textContent = (r.body && r.body.message) || 'Could not save that destination.'; return; }
                close(value);
              })
              .catch(function () { go.disabled = false; error.textContent = 'Could not save that destination.'; });
          });
          setTimeout(function () { go.focus(); }, 0);
        });
      });
  }

  function startDownload(button, itemId, destination) {
    setButtonState(button, 'busy', 'Starting', 'Starting download');

    var token = getToken();
    federationFetch('/Plugins/Federation/Download', {
      method: 'POST',
      credentials: 'same-origin',
      headers: Object.assign({ 'Content-Type': 'application/json' }, token ? { 'Authorization': 'MediaBrowser Token="' + encodeURIComponent(token) + '"' } : {}),
      body: JSON.stringify({ ItemId: itemId, Destination: destination || null })
    })
      .then(function (res) { return res.json().then(function (data) { return { ok: res.ok, data: data }; }); })
      .then(function (result) {
        if (!result.ok || !result.data || !result.data.operationId) {
          var msg = (result.data && result.data.message) || 'Could not start download';
          setButtonState(button, 'error', 'Download failed', msg);
          notifyParty(msg);
          return;
        }

        notifyParty('Downloading to this server. It shows up in the library once it finishes.');
        button.setAttribute('data-operation-id', result.data.operationId);
        nextDownloadCheck = 0;
        setActiveDownload(itemId, result.data.operationId, '');
        pollDownloadProgress(itemId, result.data.operationId, button);
      })
      .catch(function () {
        setButtonState(button, 'error', 'Download failed', 'Could not start download');
        notifyParty('Could not start the download.');
      });
  }

  // Called once at script init: resumes polling for any download that was
  // still in progress when the page was last unloaded, so a refresh
  // mid-download doesn't just silently drop it.
  function resumeActiveDownloads() {
    refreshDownloadsList(true);
    var map = loadActiveDownloads();
    Object.keys(map).forEach(function (itemId) {
      var entry = map[itemId];
      if (!entry || !entry.operationId) {
        delete map[itemId];
        return;
      }

      pollDownloadProgress(itemId, entry.operationId, null);
    });
    saveActiveDownloads(map);
  }

  // Hides this item from the admin's own local library going forward: a
  // purely local, receiving-side "don't show me this" choice (a low-quality
  // rip already owned in better quality, unwanted clutter, ...) - it never
  // reaches the friend server, which keeps sharing normally. See
  // Configuration/FederationPluginController.cs's "Hidden Items" region and
  // PluginConfiguration.HiddenFederatedItemIds for the backend half.
  function startHide(button, itemId) {
    setButtonState(button, 'busy', 'Hiding', 'Hiding this item');

    var token = getToken();
    federationFetch('/Plugins/Federation/HiddenItems/Hide', {
      method: 'POST',
      credentials: 'same-origin',
      headers: Object.assign({ 'Content-Type': 'application/json' }, token ? { 'Authorization': 'MediaBrowser Token="' + encodeURIComponent(token) + '"' } : {}),
      body: JSON.stringify({ ItemId: itemId })
    })
      .then(function (res) { return res.json().then(function (data) { return { ok: res.ok, data: data }; }); })
      .then(function (result) {
        if (!result.ok || !result.data || !result.data.success) {
          setButtonState(button, 'error', 'Hide failed', (result.data && result.data.message) || 'Could not hide this item');
          return;
        }

        setButtonState(button, 'done', 'Hidden', 'Hidden from this library');

        // The server already deleted the local item, so this page has
        // nothing left to show - stepping back is the same recovery the
        // browser's own Back button gives after any item disappears out
        // from under a detail page. A short delay lets the "Hidden" state
        // actually register before the page navigates away.
        setTimeout(function () {
          if (history.length > 1) {
            history.back();
          }
        }, 700);
      })
      .catch(function () {
        setButtonState(button, 'error', 'Hide failed', 'Could not hide this item');
      });
  }

  // Stops sharing one of this server's OWN items with every friend - the
  // opposite direction from startHide above (that suppresses a friend's item
  // locally; this stops offering one of ours to anyone). See
  // Configuration/FederationPluginController.cs's "Outgoing sharing" region
  // and PluginConfiguration.GloballyExcludedItemIds for the backend half.
  // Per-friend/per-user narrowing still lives in the settings page's Catalog
  // picker - this quick action is deliberately the broad "everyone" case only.
  function startDisableSharing(button, itemId) {
    setButtonState(button, 'busy', 'Stopping', 'Stopping sharing');

    var token = getToken();
    federationFetch('/Plugins/Federation/Sharing/Disable', {
      method: 'POST',
      credentials: 'same-origin',
      headers: Object.assign({ 'Content-Type': 'application/json' }, token ? { 'Authorization': 'MediaBrowser Token="' + encodeURIComponent(token) + '"' } : {}),
      body: JSON.stringify({ ItemId: itemId })
    })
      .then(function (res) { return res.json().then(function (data) { return { ok: res.ok, data: data }; }); })
      .then(function (result) {
        if (!result.ok || !result.data || !result.data.success) {
          setButtonState(button, 'error', 'Failed', (result.data && result.data.message) || 'Could not stop sharing this item');
          return;
        }

        sharingDisabledIds.add(normalizeId(itemId));
        setButtonState(button, 'done', 'Stopped sharing', 'Not shared with any friend');
        allCardsDirty = true;
        scheduleScan();
      })
      .catch(function () {
        setButtonState(button, 'error', 'Failed', 'Could not stop sharing this item');
      });
  }

  function startEnableSharing(button, itemId) {
    setButtonState(button, 'busy', 'Resuming', 'Resuming sharing');

    var token = getToken();
    federationFetch('/Plugins/Federation/Sharing/Enable', {
      method: 'POST',
      credentials: 'same-origin',
      headers: Object.assign({ 'Content-Type': 'application/json' }, token ? { 'Authorization': 'MediaBrowser Token="' + encodeURIComponent(token) + '"' } : {}),
      body: JSON.stringify({ ItemId: itemId })
    })
      .then(function (res) { return res.json().then(function (data) { return { ok: res.ok, data: data }; }); })
      .then(function (result) {
        if (!result.ok || !result.data || !result.data.success) {
          setButtonState(button, 'error', 'Failed', (result.data && result.data.message) || 'Could not resume sharing this item');
          return;
        }

        sharingDisabledIds.delete(normalizeId(itemId));
        setButtonState(button, 'done', 'Sharing', 'Shared per its existing per-friend settings');
        allCardsDirty = true;
        scheduleScan();
      })
      .catch(function () {
        setButtonState(button, 'error', 'Failed', 'Could not resume sharing this item');
      });
  }

  // -------------------------------------------------------------------------
  // Detail page: native-looking chrome only.
  //
  //   - The source server renders as a muted entry appended to the page's own
  //     itemMiscInfo line (the "2023 - TV-MA - 1080p" row), with the cloud
  //     glyph - same visual weight as the metadata around it, not a chip.
  //   - Download and Hide are entries in the native "..." action sheet
  //     (jellyfin-web's own more-commands menu: Refresh metadata, Delete,
  //     ...), built from that menu's own .actionSheetMenuItem markup so they
  //     read as two more native commands rather than custom chrome.
  // -------------------------------------------------------------------------

  function setButtonState(button, state, label, title) {
    if (!button) {
      return;
    }

    button.setAttribute('data-fed-state', state);
    button.title = title || '';
    var text = button.querySelector('.federation-btn-label');
    if (text) {
      text.textContent = label;
    }
  }

  // The title page on show. jellyfin-web keeps the page it came from in the
  // document, hidden: going from one title to another (More Like This, a cast
  // member's other work) leaves two title pages, and the first match in the
  // document is the hidden one. The name tag and the "..." entries then went to
  // a page nobody sees.
  function detailScope() {
    return document.querySelector('.itemDetailPage:not(.hide)')
      || document.querySelector('.page:not(.hide)')
      || document;
  }

  function injectSourceTag(rawId, srv) {
    var label = srv ? ('Streamed from ' + srv) : 'Streamed from another server';
    var name = srv || 'Another server';
    var scope = detailScope();
    var info = scope.querySelector('.itemMiscInfo-primary') || scope.querySelector('.itemMiscInfo');
    if (!info) {
      return;
    }

    var old = info.querySelector('.federation-source-tag');
    var versions = scope.querySelector('.selectSource');
    // The catalog owner may differ from the viewer's selected copy.
    // The Video dropdown already identifies the file on a merged title.
    if (versions && autoVersionOffset(versions.options)) {
      if (old) old.remove();
      return;
    }
    // MutationObserver calls scan() after our own DOM changes. Rebuilding the
    // same tag on every scan created a self-sustaining remove/add loop that
    // kept a browser busy even while the page was idle.
    if (old && old.getAttribute('data-item-id') === normalizeId(rawId)
        && old.getAttribute('data-server-name') === name) {
      return;
    }

    // Remove a tag left over from a previous item (the SPA reuses this DOM).
    if (old) {
      old.remove();
    }

    // mediaInfoItem: jellyfin-web's class for each entry on this line, so
    // the theme spaces and colours it like the year and runtime beside it.
    var tag = document.createElement('span');
    tag.className = 'mediaInfoItem federation-source-tag';
    tag.setAttribute('data-item-id', normalizeId(rawId));
    tag.setAttribute('data-server-name', name);
    tag.title = label;
    tag.innerHTML = ICON_SVG;
    var text = document.createElement('span');
    text.textContent = name;
    tag.appendChild(text);
    info.appendChild(tag);
  }

  // Builds one entry for jellyfin-web's own "..." action sheet, matching the
  // exact markup its actionsheet component renders for its own commands
  // (Refresh metadata, Delete, ...) - see actionSheetMenuItem/listItemBody/
  // listItemBodyText in jellyfin-web's bundled actionsheet component. The
  // sheet's own delegated click handler (bound on the sheet root, not on each
  // item) walks up to the nearest .actionSheetMenuItem on any click inside it
  // and closes the sheet right after - so this listener only has to run the
  // command; closing is already handled for us.
  function actionIcon(name) {
    if (name === 'visibility_off') { return EYE_OFF_SVG; }
    var paths = {
      file_download: 'M11 3h2v10l4-4 1.4 1.4L12 17l-6.4-6.6L7 9l4 4V3ZM5 19h14v2H5v-2Z',
      cloud_download: 'M19.35 10.04A7.49 7.49 0 0 0 5.3 6.25 5.5 5.5 0 0 0 6 17h13a4.5 4.5 0 0 0 .35-6.96ZM11 17v-6H8l4-5 4 5h-3v6h-2Z',
      cloud_off: 'M6 5l6 6 6-6 1 1-6 6 6 6-1 1-6-6-6 6-1-1 6-6-6-6 1-1Z',
      visibility: 'M12 5C7 5 3 8 1 12c2 4 6 7 11 7s9-3 11-7c-2-4-6-7-11-7Zm0 2c4 0 7 2 9 5-2 3-5 5-9 5s-7-2-9-5c2-3 5-5 9-5Zm0 2a3 3 0 1 0 0 6 3 3 0 0 0 0-6Z',
      groups: 'M16 11a3 3 0 1 0 0-6 3 3 0 0 0 0 6Zm-8 0a3 3 0 1 0 0-6 3 3 0 0 0 0 6Zm0 2c-2.7 0-8 1.3-8 4v3h16v-3c0-2.7-5.3-4-8-4Zm8 0c-.3 0-.7 0-1.1.1 1.3.9 2.1 2.2 2.1 3.9v3h7v-3c0-2.7-5.3-4-8-4Z'
    };
    return '<svg viewBox="0 0 24 24" fill="currentColor" focusable="false" aria-hidden="true"><path d="' + (paths[name] || paths.file_download) + '"></path></svg>';
  }

  function makeActionSheetItem(iconName, label, dataId, onClick) {
    var button = document.createElement('button');
    button.setAttribute('is', 'emby-button');
    button.type = 'button';
    button.className = 'listItem listItem-button actionSheetMenuItem federation-actionsheet-item';
    button.setAttribute('data-id', dataId);
    button.innerHTML =
      '<span class="federation-action-icon" aria-hidden="true">' + actionIcon(iconName) + '</span>' +
      '<div class="listItemBody actionsheetListItemBody"><div class="listItemBodyText actionSheetItemText federation-btn-label"></div></div>';
    button.querySelector('.federation-btn-label').textContent = label;
    button.addEventListener('click', function () { onClick(button); });
    return button;
  }

  // Waits for the actionsheet the "..." button just opened to render (there's
  // no synchronous hook: jellyfin-web looks up the item and the current
  // user's permissions, itself async, before calling into the actionsheet
  // module), then adds Download/Hide (federated item) or a sharing toggle
  // (this server's own item) to the top of it. Guards against double-injecting
  // into the same open sheet since the more-commands click handler and this
  // can both run more than once in edge cases.
  function injectActionSheetItems(rawId, isFederated) {
    var attempts = 0;
    var startedAt = Date.now();
    function tryInject() {
      var scroller = document.querySelector('.actionSheetScroller');
      if (!scroller) {
        // By the clock, not by frames: 20 frames is a third of a second, and
        // jellyfin-web asks the server about the title before it draws the menu.
        attempts++;
        if (Date.now() - startedAt < 5000 && attempts < 600) {
          requestAnimationFrame(tryInject);
        }

        return;
      }

      if (scroller.querySelector('.federation-actionsheet-item')) {
        return;
      }

      if (isFederated) {
        // Saving to the viewer's own device is jellyfin-web's own Download
        // entry: the server reports CanDownload for friends' titles and
        // answers /Items/{id}/Download itself, the same as for every app.
        var active = loadActiveDownloads()[rawId];

        if (currentUserIsAdmin) {
          if (active) {
            var downloadItem = makeActionSheetItem(
              'cloud_off',
              'Cancel server download',
              'federation-download',
              function (btn) { cancelDownload(btn); });
            downloadItem.setAttribute('data-operation-id', active.operationId);
            scroller.insertBefore(downloadItem, scroller.firstChild);
          } else {
            scroller.insertBefore(makeActionSheetItem(
              'cloud_download',
              'Download to this server',
              'federation-download-server',
              function (btn) {
                chooseDownloadDestination().then(function (destination) {
                  if (destination) { startDownload(btn, rawId, destination); }
                });
              }), scroller.firstChild);
          }

          var hideItem = makeActionSheetItem(
            'visibility_off',
            'Hide from this server',
            'federation-hide',
            function (btn) { startHide(btn, rawId); });

          scroller.insertBefore(hideItem, scroller.firstChild);
        }

        return;
      }

      if (!currentUserIsAdmin) {
        return;
      }

      var currentlyDisabled = sharingDisabledIds.has(normalizeId(rawId));
      var sharingItem = makeActionSheetItem(
        currentlyDisabled ? 'visibility' : 'visibility_off',
        currentlyDisabled ? 'Share again' : 'Stop sharing',
        'federation-sharing',
        function (btn) {
          if (currentlyDisabled) {
            startEnableSharing(btn, rawId);
          } else {
            startDisableSharing(btn, rawId);
          }
        });

      scroller.insertBefore(sharingItem, scroller.firstChild);
    }

    requestAnimationFrame(tryInject);
  }

  // jellyfin-web reuses the same itemDetails view instance (and so the same
  // .btnMoreCommands element) across navigations between different items'
  // detail pages, rather than recreating it per item - so the click listener
  // below is bound exactly once and must read the CURRENT item id/kind at
  // click time, never values captured in its own closure, or the menu would
  // keep acting on whichever item's page happened to bind it first.
  var currentItemId = null;
  var currentItemIsFederated = false;

  function bindMoreCommandsMenu() {
    // Every title page in the document, shown or kept: each has its own button.
    document.querySelectorAll('.btnMoreCommands').forEach(function (btn) {
      if (btn.dataset.federationBound) {
        return;
      }

      btn.dataset.federationBound = 'true';
      btn.addEventListener('click', function () {
        if (currentItemId) {
          injectActionSheetItems(currentItemId, currentItemIsFederated);
        }
      });
    });
  }

  var editionView;
  function renderEditions() {
    var page = document.querySelector('.itemDetailPage:not(.hide)');
    var host = page && page.querySelector('.trackSelections');
    var token = getToken();
    var id = normalizeId(currentItemId);
    if (editionView && (host !== editionView.host || token !== editionView.token || id !== editionView.id)) {
      editionView.links.remove();
      editionView = null;
    }
    if (!host || !token || !recentImports || !/^[a-f0-9]{32}$/.test(id)) { return; }
    if (editionView && Date.now() < editionView.expires) {
      if (editionView.links.childElementCount && !host.contains(editionView.links)) { host.appendChild(editionView.links); }
      return;
    }
    if (editionView) { editionView.links.remove(); }
    var links = document.createElement('div');
    var view = editionView = { host: host, token: token, id: id, links: links, expires: Date.now() + 60000 };
    federationFetch('/Plugins/Federation/Editions/' + id, { cache: 'no-store' })
      .then(function (response) { return response.ok && response.status !== 204 ? response.json() : []; })
      .then(function (rows) {
        if (view !== editionView || token !== getToken() || !host.isConnected || !Array.isArray(rows)) { return; }
        var server = '';
        try { server = window.ApiClient.serverId(); } catch (_) { /* local detail */ }
        rows.forEach(function (row) {
          if (!row || !/^[a-f0-9]{32}$/i.test(row.id) || row.id === id || typeof row.label !== 'string') { return; }
          if (!links.childElementCount) {
            links.className = 'federation-editions';
            links.appendChild(document.createTextNode('Other editions'));
          }
          var link = document.createElement('a');
          link.href = '#/details?id=' + row.id + (server ? '&serverId=' + encodeURIComponent(server) : '');
          link.textContent = row.label + (Number.isSafeInteger(row.minutes) && row.minutes > 0 ? ' · ' + row.minutes + ' min' : '');
          links.appendChild(link);
        });
        if (links.childElementCount) { host.appendChild(links); }
      }).catch(function () { /* optional links never block the player */ });
  }

  function badgeDetailPage() {
    var match = location.href.match(/[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}/i);
    var rawId = match ? match[0] : null;
    var id = rawId ? normalizeId(rawId) : null;

    if (!id) {
      currentItemId = null;
      return;
    }

    if (unavailableIds.has(id)) {
      currentItemId = null;
      document.querySelectorAll('.federation-source-tag').forEach(function (tag) { tag.remove(); });
      return;
    }

    if (federatedIds.has(id)) {
      currentItemId = rawId;
      currentItemIsFederated = true;
      if (!useJellyfinLayout) { injectSourceTag(rawId, federatedIds.get(id)); }
      bindMoreCommandsMenu();
      return;
    }

    // Not federated - only offer the sharing toggle on an actual media detail
    // page (has the runtime/year/rating info line every playable item shows),
    // not a Person/Studio/Genre page or anything else that happens to carry a
    // guid in its URL but isn't one of this server's own shareable items.
    var detail = detailScope();
    var isMediaPage = !!(detail.querySelector('.itemMiscInfo-primary') || detail.querySelector('.itemMiscInfo'));
    if (!isMediaPage) {
      currentItemId = null;
      return;
    }

    currentItemId = rawId;
    currentItemIsFederated = false;
    bindMoreCommandsMenu();
  }

  // Only real poster cards. "[data-id]" alone also matches the action buttons
  // inside a card's hover overlay (played, favourite, context menu) and the
  // card's own text/footer container - all of which carry the same data-id -
  // so every federated title sprouted the icon three or four times over,
  // including in the middle of the hover controls. Restricting to the card
  // element itself gives exactly one badge per title.
  var CARD_SELECTOR = '.card[data-id], .listItem[data-id]';
  var allCardsDirty = true;
  var dirtyCards = new Set();
  var dirtyContainers = new Set();
  var lastRoute, lastViewer, lastOrigin, lastApi;
  var ORIGIN_STORAGE_KEY = 'federation-origin-filter';
  var ORIGIN_OTHER = 'Other servers';

  function getOriginFilter() {
    if (useJellyfinLayout) { return 'all'; }
    try {
      return sessionStorage.getItem(ORIGIN_STORAGE_KEY) || 'all';
    } catch (e) {
      return 'all';
    }
  }

  function setOriginFilter(mode) {
    var changed = getOriginFilter() !== mode;
    try {
      sessionStorage.setItem(ORIGIN_STORAGE_KEY, mode);
    } catch (e) { /* sessionStorage unavailable */ }

    if (changed) {
      allCardsDirty = true;
      // Session teardown clears the filter without touching the next viewer's state.
      if (sessionToken && sessionToken === getToken()) { resetVisibleLibrary(); }
    }
  }

  // Follow the visible grid's own React ancestors. Other open pages, stale
  // views and third-party localStorage entries must retain their positions.
  function resetVisibleLibrary() {
    if (!/^#!?\/(movies|tv|list|music)(?:\.html)?(?:[?\/]|$)/i.test(location.hash)) { return; }
    var page = originHostPage();
    var node = page && originGrid(page);
    try {
      var fiber;
      while (node && !fiber) {
        var key = Object.keys(node).find(function (name) { return name.indexOf('__reactFiber$') === 0; });
        if (key) { fiber = node[key]; }
        if (node === page) { break; }
        node = node.parentElement;
      }
      for (var depth = 0; fiber && depth < 100; depth++, fiber = fiber.return) {
        var hook = fiber.memoizedState;
        for (var n = 0; hook && typeof hook === 'object' && 'memoizedState' in hook && n < 80; n++, hook = hook.next) {
          var state = hook.memoizedState;
          if (!state || typeof state.StartIndex !== 'number' || typeof state.ViewMode !== 'string'
              || !hook.queue || typeof hook.queue.dispatch !== 'function') { continue; }
          // The DOM pointer can reference the previous render. Always check
          // the live value in React's updater, even when the old offset was 0.
          hook.queue.dispatch(function (previous) {
            return previous && previous.StartIndex > 0 ? Object.assign({}, previous, { StartIndex: 0 }) : previous;
          });
          return;
        }
      }
    } catch (e) { /* Legacy grids refresh through notifyRefreshNeeded. */ }
  }

  // The server names of the last catalogue, kept in this browser so the tabs
  // are drawn with the page instead of a moment later, when the catalogue
  // request has come back. Names only; replaced by every catalogue answer.
  var ORIGIN_NAMES_KEY = 'federationOriginNames';
  var catalogLoaded = false;
  var hasDirectFriends = false;
  var hasFlex = false;
  var offlineSources = 0;
  var recentImports = false;

  function rememberedFriendNames() {
    try {
      var kept = JSON.parse(window.localStorage.getItem(ORIGIN_NAMES_KEY) || 'null');
      if (kept && kept.token === tokenMark() && Array.isArray(kept.names)) {
        return kept.names.filter(function (n) { return typeof n === 'string' && n; }).slice(0, 50);
      }
    } catch (e) { /* nothing remembered */ }

    return [];
  }

  function rememberFriendNames() {
    try {
      window.localStorage.setItem(ORIGIN_NAMES_KEY, JSON.stringify({ token: tokenMark(), names: uniqueFriendNames() }));
    } catch (e) { /* storage is optional */ }
  }

  // Tells one signed-in person's list from another's without storing the token.
  function tokenMark() {
    var token = getToken() || '';
    var mark = 0;
    for (var i = 0; i < token.length; i++) {
      mark = (mark * 31 + token.charCodeAt(i)) % 2147483647;
    }

    return token ? String(mark) : '';
  }

  function uniqueFriendNames() {
    return catalogLoaded ? catalogNames : rememberedFriendNames();
  }

  function originModeForCard(id) {
    if (!federatedIds.has(id)) {
      return 'local';
    }

    var name = (federatedIds.get(id) || '').trim() || ORIGIN_OTHER;
    return 'friend:' + name;
  }

  // Library-browsing routes only. On a details page the same /Items queries
  // load a show's seasons and episodes or a collection's titles, and filtering
  // those by origin made a friend's show look empty under "This server".
  function originFilterActive() {
    return /^#!?\/(home|movies|tv|search|list|music)(\.html)?(?=[?\/#]|$)/i.test(window.location.hash || '');
  }

  // Library grids, where every card comes from an /Items query the server has
  // already narrowed to the chosen server. That answer also holds titles this
  // server owns that the chosen server has too, which the browser cannot tell
  // from other own titles, so it must not hide cards there.
  // Since 0.0.229 the home rows and search are answered that way too.
  function originServerFiltered() {
    return /^#!?\/(home|search|movies|tv|list|music)(\.html)?(?=[?\/#]|$)/i.test(window.location.hash || '');
  }

  // With no overlays, offline cards, or admin actions, leave the grid
  // entirely to Jellyfin. Remove any decorations from a previous mode once.
  function standardGrid() {
    return useJellyfinLayout && !currentUserIsAdmin && !unavailableIds.size && !activeDownloadsByItem.size;
  }

  function applyOriginVisibility() {
    if (standardGrid()) {
      if (allCardsDirty || lastOrigin !== 'all') {
        document.querySelectorAll('.federation-origin-hidden').forEach(function (el) { el.classList.remove('federation-origin-hidden'); });
        document.querySelectorAll('.federation-badge-corner,.federation-download-ring,.federation-origin-empty').forEach(function (el) { el.remove(); });
        document.querySelectorAll('[data-federation-badge]').forEach(function (el) {
          el.removeAttribute('data-federation-badge');
          delete el.__fedCard;
        });
      }
      lastOrigin = 'all';
      allCardsDirty = false;
      dirtyCards.clear();
      dirtyContainers.clear();
      return;
    }
    // Read the route and session storage once for the whole grid. Server
    // tabs already contain local titles with other copies on that server.
    var mode = originFilterActive() ? getOriginFilter() : 'all';
    var serverFiltered = (mode === 'friends' || mode.indexOf('friend:') === 0) && originServerFiltered();
    var full = allCardsDirty || mode !== lastOrigin;
    lastOrigin = mode;
    allCardsDirty = false;
    var cards = full ? document.querySelectorAll(CARD_SELECTOR) : dirtyCards;
    cards.forEach(function (el) {
      if (!el.isConnected) { return; }
      var id = normalizeId(el.getAttribute('data-id'));
      badgeCard(el, id);
      if (!full && el.parentNode && el.parentNode.classList && el.parentNode.classList.contains('itemsContainer')) {
        dirtyContainers.add(el.parentNode);
      }
      var hide = unavailableIds.has(id) || (mode !== 'all' && !serverFiltered && originModeForCard(id) !== mode);
      el.classList.toggle('federation-origin-hidden', hide);
    });

    dirtyCards.clear();
    var containers = full ? document.querySelectorAll('.itemsContainer') : dirtyContainers;
    containers.forEach(function (container) {
      if (!container.isConnected) { return; }
      var empty = container.querySelector(':scope > .federation-origin-empty');
      if (mode === 'all') {
        if (empty) {
          empty.setAttribute('data-show', '0');
        }

        return;
      }

      var visibleCard = container.querySelector(':scope > .card[data-id]:not(.federation-origin-hidden), :scope > .listItem[data-id]:not(.federation-origin-hidden)');
      if (!empty) {
        empty = document.createElement('p');
        empty.className = 'federation-origin-empty';
        container.appendChild(empty);
      }

      // Replacing identical text wakes the MutationObserver forever.
      if (!empty.textContent) { empty.textContent = 'No titles from this source in the current view.'; }
      empty.setAttribute('data-show', visibleCard ? '0' : '1');
    });
    dirtyContainers.clear();
  }

  function joinQueryTag(existing, tag) {
    if (!tag) {
      return existing;
    }

    if (Array.isArray(existing)) {
      return existing.indexOf(tag) >= 0 ? existing : existing.concat([tag]);
    }

    var current = existing ? String(existing) : '';
    if (!current) {
      return tag;
    }

    var parts = current.split(',');
    if (parts.indexOf(tag) >= 0) {
      return current;
    }

    return current + ',' + tag;
  }

  function applyOriginToOptions(options) {
    var mode = getOriginFilter();
    if (!options || mode === 'all' || !originFilterActive()) {
      return;
    }

    if (mode === 'local') {
      options.ExcludeItemTags = joinQueryTag(options.ExcludeItemTags, 'Federated');
      return;
    }

    if (mode === 'friends') {
      options.federationFriends = hasFlex ? 'imports' : '1';
    } else if (mode.indexOf('friend:') === 0) {
      options.federationOrigin = mode.slice(7);
    }
  }

  function isItemsListUrl(url) {
    if (!url || url.indexOf('/Plugins/') !== -1) {
      return false;
    }

    var path = String(url).split('?')[0];
    return /\/Items\/?$/.test(path) || /\/Users\/[^/]+\/Items\/?$/.test(path) || isHomeRowUrl(path);
  }

  // The home page's rows: Recently Added, Continue Watching, Next Up. The
  // server narrows their answers to the chosen tab (FederationLocalOnlyItemsFilter).
  function isHomeRowUrl(path) {
    return /\/(Users\/[^/]+\/)?Items\/(Latest|Resume)\/?$/.test(path)
      || /\/UserItems\/Resume\/?$/.test(path)
      || /\/Shows\/NextUp\/?$/.test(path);
  }

  function applyOriginToUrl(url) {
    var mode = getOriginFilter();
    if (mode === 'all' || !originFilterActive() || !isItemsListUrl(url)) {
      return url;
    }

    try {
      var parsed = new URL(url, window.location.origin);
      if (mode === 'local') {
        parsed.searchParams.set('ExcludeItemTags', joinQueryTag(parsed.searchParams.get('ExcludeItemTags'), 'Federated'));
      } else if (mode === 'friends') {
        parsed.searchParams.set('federationFriends', hasFlex ? 'imports' : '1');
      } else if (mode.indexOf('friend:') === 0) {
        parsed.searchParams.set('federationOrigin', mode.slice(7));
      }

      // An address on another origin (an app shell pointed at this server) keeps it.
      if (/^[a-z][a-z0-9+.-]*:\/\//i.test(String(url))) {
        return parsed.href;
      }

      return parsed.pathname + parsed.search + parsed.hash;
    } catch (e) {
      return url;
    }
  }

  function hookOriginQueries() {
    if (!window.__federationOriginFetchHook) {
      window.__federationOriginFetchHook = true;
      var origFetch = window.fetch;
      window.fetch = function (input, init) {
        try {
          var url = typeof input === 'string' ? input : (input && input.url);
          var next = url ? applyOriginToUrl(url) : url;
          if (next && next !== url) {
            input = typeof input === 'string' ? next : new Request(next, input);
          }
        } catch (e) { /* leave the request unchanged */ }

        return origFetch.call(this, input, init);
      };
    }

    // The newer library pages ask through XMLHttpRequest, not fetch: without
    // this the server never heard about the chosen tab and the browser could
    // only hide cards on the page it was given.
    if (!window.__federationOriginXhrHook && window.XMLHttpRequest && window.XMLHttpRequest.prototype) {
      window.__federationOriginXhrHook = true;
      var origOpen = window.XMLHttpRequest.prototype.open;
      window.XMLHttpRequest.prototype.open = function (method, url) {
        var args = Array.prototype.slice.call(arguments);
        try {
          if (typeof url === 'string' || (url && typeof url.href === 'string')) {
            var text = typeof url === 'string' ? url : url.href;
            var next = applyOriginToUrl(text);
            if (next && next !== text) {
              args[1] = next;
            }
          }
        } catch (e) { /* leave the request unchanged */ }

        return origOpen.apply(this, args);
      };
    }

    if (!window.ApiClient || window.ApiClient.__federationOriginHook) {
      return;
    }

    window.ApiClient.__federationOriginHook = true;
    if (typeof window.ApiClient.getItems === 'function') {
      var origGetItems = window.ApiClient.getItems.bind(window.ApiClient);
      window.ApiClient.getItems = function (userId, options) {
        options = Object.assign({}, options || {});
        applyOriginToOptions(options);
        return origGetItems(userId, options);
      };
    }
  }

  // The newer library pages keep their lists in a query cache that the page
  // owns. It is reached through the page's own root so the lists can be asked
  // for again; null when this build of the web client has none.
  function findQueryClient() {
    var found = null;
    try {
      walkPageFibers(function (fiber) {
        var props = fiber.memoizedProps;
        if (props && props.client && typeof props.client.invalidateQueries === 'function') {
          found = props.client;
          return true;
        }

        return false;
      });
    } catch (e) { /* not this kind of page */ }

    return found;
  }

  // Visits the parts of the page jellyfin-web built itself, top down, until
  // the visitor says it has what it wanted. Does nothing on a build without them.
  function walkPageFibers(visit) {
    var host = null;
    var nodes = document.querySelectorAll('body > div, body > div > div');
    for (var n = 0; n < nodes.length && !host; n++) {
      var keys = Object.keys(nodes[n]);
      for (var k = 0; k < keys.length; k++) {
        if (keys[k].indexOf('__reactContainer$') === 0) {
          host = nodes[n][keys[k]];
          break;
        }
      }
    }

    var queue = host ? [host.stateNode && host.stateNode.current ? host.stateNode.current : host] : [];
    for (var seen = 0; seen < queue.length && seen < 6000; seen++) {
      var fiber = queue[seen];
      if (!fiber) {
        continue;
      }

      if (visit(fiber)) {
        return;
      }

      if (fiber.child) { queue.push(fiber.child); }
      if (fiber.sibling) { queue.push(fiber.sibling); }
    }
  }

  // Jellyfin 12.4 caches home rows even when they have no active observer.
  // Invalidate only the current view. TanStack refetches active matches and
  // the home containers below can then ask for fresh, correctly filtered rows.
  function sourceQueryFilter() {
    var hash = location.hash.split('?');
    var route = hash[0].replace(/^#!?\//, '').replace(/\.html$/, '').toLowerCase();
    var params = new URLSearchParams(hash.slice(1).join('?'));
    var parent = params.get('topParentId') || params.get('parentId');
    var term = params.get('query');
    var viewer = currentUserId();
    return function (query) {
      var key = query.queryKey;
      if (!viewer || !Array.isArray(key)) { return false; }
      if (route === 'search') {
        return key[0] === 'Search' && term && key[key.length - 1] === term && query.isActive();
      }
      if (key[0] !== 'User' || key[1] !== viewer) { return false; }
      if (route === 'home') {
        return ['ResumeItems', 'NextUp', 'LatestMedia'].indexOf(key[2]) >= 0;
      }
      return key[2] === 'Items' && key[4] === 'ViewByType'
        && (parent ? key[3] === parent : query.isActive());
    };
  }

  // React's dispatch resets the mounted view but Jellyfin 12.4 can leave
  // its saved offset intact. Use the active query's exact view and library,
  // and skip any key whose saved state no longer matches what was on screen.
  function resetStoredView(query) {
    var key = query.queryKey;
    if (key[0] !== 'User' || key[4] !== 'ViewByType' || !key[3] || !key[5] || !query.isActive()) { return; }
    var view = key[6] && key[6].libraryViewSettings;
    if (!view || !view.ViewMode || !(view.StartIndex > 0)) { return; }
    try {
      var name = key[5] + ' - ' + key[3];
      var kept = JSON.parse(window.localStorage.getItem(name));
      if (kept && kept.ViewMode === view.ViewMode && kept.StartIndex === view.StartIndex) {
        kept.StartIndex = 0;
        window.localStorage.setItem(name, JSON.stringify(kept));
      }
    } catch (e) { /* Storage is optional. */ }
  }

  function reloadLibraryItems() {
    var page = originHostPage();
    if (!page) { return false; }
    var asked = false;
    try {
      var client = findQueryClient();
      if (client && typeof client.getQueryCache === 'function') {
        var matches = sourceQueryFilter();
        var related = client.getQueryCache().getAll().filter(matches);
        if (related.length) {
          related.forEach(resetStoredView);
          client.invalidateQueries({ predicate: matches, refetchType: 'active' });
          asked = true;
        }
      }
    } catch (e) { /* fall through */ }

    page.querySelectorAll('.itemsContainer').forEach(function (container) {
      var tab = container.closest('.pageTabContent');
      if (container.closest('.hide') || (tab && !tab.classList.contains('is-active'))) { return; }
      try {
        if (typeof container.notifyRefreshNeeded === 'function') {
          container.notifyRefreshNeeded(true);
          asked = true;
        }
      } catch (e) { /* visibility filter still applies */ }
    });
    return asked;
  }

  function originHostPage() {
    var page = document.querySelector('.page:not(.hide)');
    if (!page) {
      return null;
    }

    if (page.classList.contains('type-interior') || page.id === 'federationConfigPage' || page.classList.contains('itemDetailPage')) {
      return null;
    }

    if (/#!\/details/i.test(location.hash || location.href || '')) {
      return null;
    }

    if (page.classList.contains('libraryPage') || page.classList.contains('homePage') || page.classList.contains('searchPage')) {
      return page;
    }

    return null;
  }

  // The grid the tabs sit above on a library page: the first one on show.
  function originGrid(page) {
    if (!page.classList.contains('libraryPage')) {
      return null;
    }

    var grids = page.querySelectorAll('.itemsContainer');
    for (var i = 0; i < grids.length; i++) {
      var tab = grids[i].closest('.pageTabContent');
      if (!grids[i].closest('.hide') && (!tab || tab.classList.contains('is-active'))) {
        return grids[i];
      }
    }

    return null;
  }

  function originToolbar(page) {
    return page.querySelector('.itemsViewSettingsContainer')
      || page.querySelector('.btnFilter-wrapper')
      || (page.querySelector('.btnFilter') && page.querySelector('.btnFilter').parentElement)
      || page.querySelector('.padded-left.padded-right.padded-top')
      || page.querySelector('.padded-left.padded-right');
  }

  function revealSource(bar, tab) {
    if (!tab || bar.scrollWidth <= bar.clientWidth) { return; }
    // Move only the strip, never the whole home page.
    var box = bar.getBoundingClientRect();
    var item = tab.getBoundingClientRect();
    if (item.left < box.left + 6) { bar.scrollLeft += item.left - box.left - 6; }
    else if (item.right > box.right - 6) { bar.scrollLeft += item.right - box.right + 6; }
  }

  function renderOriginFilter() {
    if (useJellyfinLayout) { applyOriginVisibility(); return; }
    hookOriginQueries();
    var page = originHostPage();
    document.querySelectorAll('.federation-origin-filter').forEach(function (bar) {
      if (!page || !page.contains(bar)) {
        bar.remove();
      }
    });

    if (!page) {
      applyOriginVisibility();
      return;
    }

    var friends = uniqueFriendNames();
    var mode = getOriginFilter();
    if (catalogLoaded && ((mode === 'friends' && !hasDirectFriends && !hasFlex)
        || (mode.indexOf('friend:') === 0 && friends.indexOf(mode.slice(7)) < 0))) {
      setOriginFilter('all');
      mode = 'all';
      reloadLibraryItems();
    }
    var signature = hasDirectFriends + '|' + hasFlex + '|' + offlineSources + '|' + friends.join('\t') + '|' + mode;
    var bar = page.querySelector(':scope .federation-origin-filter');
    var grid = originGrid(page);
    if (bar && grid && grid.parentNode && bar.nextElementSibling !== grid) {
      // The page drew another grid (another tab of the library): follow it.
      grid.parentNode.insertBefore(bar, grid);
    }

    if (!bar) {
      // A library page whose grid is not drawn yet gets its tabs when it is.
      var toolbar = grid || page.classList.contains('libraryPage') ? null : originToolbar(page);
      if (!grid && (!toolbar || !toolbar.parentNode)) {
        applyOriginVisibility();
        return;
      }

      bar = document.createElement('div');
      bar.className = 'federation-origin-filter padded-left padded-right';
      bar.setAttribute('role', 'tablist');
      bar.setAttribute('aria-label', 'Library source');
      if (grid) {
        grid.parentNode.insertBefore(bar, grid);
      } else {
        toolbar.parentNode.insertBefore(bar, toolbar.nextSibling);
      }

      // Arrow keys preview a tab. Enter or Space confirms so arrowing past
      // several friends does not reload the grid for each one.
      bar.addEventListener('keydown', function (event) {
        if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) { return; }
        var tabs = bar.querySelectorAll('[role="tab"]');
        var current = Array.prototype.indexOf.call(tabs, event.target);
        if (current < 0) { return; }
        var index;
        if (event.key === 'Home') { index = 0; }
        else if (event.key === 'End') { index = tabs.length - 1; }
        else if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
          var rtl = window.getComputedStyle(bar).direction === 'rtl';
          var step = (event.key === 'ArrowRight') !== rtl ? 1 : -1;
          index = (current + step + tabs.length) % tabs.length;
        } else { return; }
        event.stopPropagation();
        event.preventDefault();
        tabs[current].tabIndex = -1;
        tabs[index].tabIndex = 0;
        tabs[index].focus({ preventScroll: true });
        revealSource(bar, tabs[index]);
      });
      bar.addEventListener('focusout', function (event) {
        if (bar.contains(event.relatedTarget)) { return; }
        bar.querySelectorAll('[role="tab"]').forEach(function (tab) {
          tab.tabIndex = tab.getAttribute('aria-selected') === 'true' ? 0 : -1;
        });
      });
      bar.addEventListener('click', function (event) {
        var tab = event.target.closest('.federation-origin-tab');
        if (!tab) {
          return;
        }

        event.preventDefault();
        var next = tab.getAttribute('data-origin') || 'all';
        if (next.indexOf('friend:') === 0) {
          try {
            next = 'friend:' + decodeURIComponent(next.slice(7));
          } catch (e) { /* keep encoded value */ }
        }

        if (next === getOriginFilter()) {
          bar.querySelectorAll('[role="tab"]').forEach(function (el) { el.tabIndex = el === tab ? 0 : -1; });
          revealSource(bar, tab);
          return;
        }
        var restoreFocus = document.activeElement === tab;
        setOriginFilter(next);
        renderOriginFilter();
        if (restoreFocus) {
          var active = bar.querySelector('[aria-selected="true"]');
          if (active) { active.focus({ preventScroll: true }); }
        }
        if (!reloadLibraryItems() && originServerFiltered()) {
          // Nothing on this page can be asked to load again: load the page
          // again, the choice is kept for the session.
          try { window.location.reload(); } catch (e) { /* cards are still hidden in place */ }
        }
      });
    }

    if (bar.getAttribute('data-signature') === signature) {
      applyOriginVisibility();
      return;
    }

    var tabs = [{ origin: 'all', label: 'All' }, { origin: 'local', label: 'This server' }];
    if (hasDirectFriends || hasFlex) {
      tabs.push({ origin: 'friends', label: hasFlex ? 'Imported' : 'Friends only',
        hint: hasFlex ? 'From friends and Flex, excluding local copies' : 'From friends, excluding local copies' });
    }
    friends.forEach(function (name) {
      tabs.push({ origin: 'friend:' + encodeURIComponent(name), label: name });
    });

    bar.setAttribute('data-signature', signature);
    bar.setAttribute('data-empty', friends.length === 0 && !hasDirectFriends && !hasFlex ? '1' : '0');
    bar.innerHTML = '<span class="federation-origin-label" aria-hidden="true">Source</span>' + tabs.map(function (tab) {
      var selected = tab.origin.indexOf('friend:') === 0
        ? mode === 'friend:' + decodeURIComponent(tab.origin.slice(7)) : mode === tab.origin;
      return '<button type="button" class="federation-origin-tab" role="tab" data-origin="'
        + tab.origin + '" aria-selected="' + (selected ? 'true' : 'false') + '"'
        + ' tabindex="' + (selected ? '0' : '-1') + '" title="' + escapeHtml(tab.hint || tab.label) + '">'
        + tab.label.replace(/&/g, '&amp;').replace(/</g, '&lt;') + '</button>';
    }).join('');
    if (offlineSources) {
      var notice = document.createElement('span');
      notice.className = 'federation-offline-note';
      notice.textContent = offlineSources + (offlineSources === 1 ? ' source offline' : ' sources offline');
      notice.title = 'Unavailable titles return when the source reconnects. Nothing was deleted.';
      bar.appendChild(notice);
    }
    revealSource(bar, bar.querySelector('[aria-selected="true"]'));
    applyOriginVisibility();
  }

  // On an enriched item the separate Version list and disabled Video row describe
  // the same choice. Present that choice once, in Video, as resolution / bitrate /
  // codec / server. Keep Jellyfin's native selectSource in sync: its change handler
  // refreshes audio and subtitles, and play uses its value as mediaSourceId.
  // Let the native select own all choices. On narrow screens only, show its
  // selected label below the control so the source at the end stays readable.
  // Federated titles can have one automatic selector ahead of the real
  // files. Keep both controls in sync without counting it as another file.
  function autoVersionOffset(options) {
    return options.length > 2 && options[0].textContent === 'Auto' ? 1 : 0;
  }

  function syncCopySummary(form, source) {
    var container = form.querySelector('.selectVideoContainer');
    var summary = form.querySelector('.federation-copy-summary');
    var selected = source && source.options[source.selectedIndex];
    if (!container || !selected) {
      if (summary) { summary.remove(); }
      return;
    }
    if (!summary) {
      summary = document.createElement('div');
      summary.className = 'federation-copy-summary';
      summary.setAttribute('role', 'status');
      summary.appendChild(document.createElement('small'));
      summary.appendChild(document.createElement('span'));
      container.parentNode.insertBefore(summary, container.nextSibling);
    }
    var offset = autoVersionOffset(source.options);
    var files = source.options.length - offset;
    var count = offset && source.selectedIndex === 0 ? files + ' versions available'
      : 'Selected version · ' + (source.selectedIndex + 1 - offset) + ' of ' + files;
    if (summary.firstChild.textContent !== count) { summary.firstChild.textContent = count; }
    if (summary.lastChild.textContent !== selected.textContent) { summary.lastChild.textContent = selected.textContent; }
  }

  function syncVideoCopyPickers() {
    document.querySelectorAll('.trackSelections').forEach(function (form) {
      var source = form.querySelector('.selectSource');
      var video = form.querySelector('.selectVideo');
      if (!source || !video) {
        syncCopySummary(form, null);
        return;
      }

      var options = Array.prototype.slice.call(source.options || []);
      var enriched = options.length > 1 && options.some(function (option) {
        // Federation labels begin with the known resolution. Titles merely
        // containing a middle dot must not turn a native version picker over.
        return /^\d+p · /.test(option.textContent || '');
      });
      var sourceContainer = form.querySelector('.selectSourceContainer');
      if (!enriched) {
        syncCopySummary(form, null);
        if (video.getAttribute('data-federation-copy-picker') === '1') {
          video.removeAttribute('data-federation-copy-picker');
          var oldCount = form.__fedVersionCount;
          if (oldCount) { oldCount.remove(); form.__fedVersionCount = null; }
          video.__federationCopyValues = null;
          if (sourceContainer && options.length < 2) {
            sourceContainer.classList.add('hide');
          }
        }

        return;
      }

      video.setAttribute('data-federation-copy-picker', '1');
      if (sourceContainer) {
        sourceContainer.classList.add('hide');
      }

      // The Video control reserves its right edge for the dropdown arrow.
      // Put this by the runtime so a phone keeps the full width of the picker.
      var page = form.closest('.itemDetailPage');
      var container = (page && page.querySelector('.itemMiscInfo-primary')) || form.querySelector('.selectVideoContainer');
      if (container) {
        var count = container.querySelector('.federation-version-count');
        if (!count) {
          count = document.createElement('span');
          count.className = 'federation-version-count';
          container.appendChild(count);
        }
        if (form.__fedVersionCount && form.__fedVersionCount !== count) { form.__fedVersionCount.remove(); }
        form.__fedVersionCount = count;
        var label = (options.length - autoVersionOffset(options)) + ' versions';
        if (count.textContent !== label) { count.textContent = label; }
      }
      var values = options.map(function (option) { return option.value + '|' + option.textContent; });
      var unchanged = video.__federationCopyValues
        && video.__federationCopyValues.join('\n') === values.join('\n')
        && video.options.length === options.length
        && video.value === source.value
        && !video.disabled;
      if (!unchanged) {
        video.innerHTML = '';
        options.forEach(function (sourceOption) {
          var option = document.createElement('option');
          option.value = sourceOption.value;
          option.textContent = sourceOption.textContent;
          video.appendChild(option);
        });
        video.value = source.value;
        video.__federationCopyValues = values;
      }

      syncCopySummary(form, source);
      video.removeAttribute('disabled');
      if (!video.__federationCopyPickerBound) {
        video.__federationCopyPickerBound = true;
        video.addEventListener('change', function () {
          if (video.getAttribute('data-federation-copy-picker') !== '1') {
            return;
          }

          var activeSource = form.querySelector('.selectSource');
          if (!activeSource) { return; }
          activeSource.value = video.value;
          if (activeSource.value === video.value) {
            syncCopySummary(form, activeSource);
            activeSource.dispatchEvent(new window.Event('change', { bubbles: true }));
          }
        });
      }
    });
  }

  // Movie requests — private to one signed-in viewer on one Jellyfin server.
  var syncMovieRequests = (function () {
    var session;
    var prefix = 'fedMovieRequests';
    function field(obj, name) {
      return obj && (obj[name] !== undefined ? obj[name] : obj[name.charAt(0).toLowerCase() + name.slice(1)]);
    }
    function guid(id) { return typeof id === 'string' && /^[0-9a-f]{32}$/i.test(normalizeId(id)) ? normalizeId(id) : ''; }
    function element(parent, tag, text, suffix) {
      var node = document.createElement(tag);
      if (suffix) { node.id = prefix + suffix; }
      if (text) { node.textContent = text; }
      parent.appendChild(node);
      return node;
    }
    function button(parent, text, action, suffix) {
      var node = element(parent, 'button', text, suffix);
      node.type = 'button';
      node.className = 'emby-button raised';
      node.onclick = action;
      return node;
    }
    function active(s) {
      return session === s && currentUserId() === s.user && getToken() === s.token && window.ApiClient === s.client;
    }
    function request(s, path, body) {
      if (!active(s)) { return Promise.reject(); }
      var options = { cache: 'no-store' };
      if (body) {
        options.method = 'POST';
        options.headers = { 'Content-Type': 'application/json' };
        options.body = JSON.stringify(body);
      }
      return federationFetch('/Plugins/Federation/MovieRequests' + path, options).then(function (response) {
        if (!response.ok) { throw response.status; }
        return response.status === 204 ? null : response.json();
      });
    }
    function close(s) {
      if (s.dialog) { s.dialog.remove(); s.dialog = null; }
    }
    function link(s, parent, id) {
      var a = element(parent, 'a', 'Open movie');
      a.href = '#/details?id=' + guid(id);
      a.onclick = function (event) { if (!active(s)) { event.preventDefault(); } close(s); };
    }
    function send(s, route, film, parent) {
      var panel = s.dialog;
      parent.textContent = 'Sending…';
      request(s, '/Submit', { Route: route, Film: film }).then(function () {
        if (active(s) && panel === s.dialog) { parent.textContent = 'Request sent.'; refresh(s); }
      }).catch(function (code) {
        if (!active(s) || panel !== s.dialog) { return; }
        parent.textContent = code === 409 ? 'Check again. This movie may already be available or requested.' :
          code === 429 ? 'Request limit reached. Try again later.' : 'Could not confirm delivery. Check My requests before trying again.';
        refresh(s);
      });
    }
    function offer(s, parent, label, route, film) {
      var action = button(parent, label, function () {
        if (action.disabled || !action.isConnected) { return; }
        action.disabled = true;
        send(s, route, film, parent);
      });
    }
    function paint(s, rows) {
      var unread = 0;
      var list = s.dialog && s.dialog.querySelector('#' + prefix + 'List');
      if (list) { list.textContent = rows.length ? '' : 'No open requests.'; }
      rows.forEach(function (row) {
        var id = guid(field(row, 'Id'));
        var state = field(row, 'State');
        var film = field(row, 'Film');
        if (!id || !film) { return; }
        var ready = state === 'Available' && guid(field(row, 'ItemId'));
        if (ready && field(row, 'Unread')) { unread++; }
        if (!list) { return; }
        var title = field(film, 'Title') + ' (' + field(film, 'Year') + ')';
        var line = element(list, 'div');
        element(line, 'span', title + ' · ' + (ready ? 'Available' : state === 'Approved' ? 'Approved, waiting for a copy' :
          state === 'Denied' ? 'Declined' : state === 'Pending' ? 'Pending review' : 'Not confirmed'));
        if (ready) { link(s, line, ready); }
        if (ready || state === 'Denied') {
          var dismiss = button(line, 'Dismiss', function () {
            dismiss.disabled = true;
            request(s, '/' + id + '/Seen', {}).then(function () { if (active(s)) { refresh(s); } })
              .catch(function () { dismiss.disabled = false; dismiss.textContent = 'Try again'; });
          });
          dismiss.setAttribute('aria-label', 'Dismiss ' + title);
        } else if (guid(field(row, 'RetryRoute'))) {
          offer(s, line, 'Retry request for ' + title, field(row, 'RetryRoute'), film);
        }
      });
      var label = unread ? 'Requested movies available: ' + unread : 'Request a movie';
      s.button.title = label;
      s.button.setAttribute('aria-label', label);
      s.count.textContent = unread ? String(unread) : '';
      if (s.notice) { s.notice.remove(); s.notice = null; }
      if (unread && unread !== s.unread && !s.dialog) {
        var notice = s.notice = button(document.body, 'A requested movie is available. View requests', function () {
          notice.remove(); open(s);
        }, 'Notice');
        window.setTimeout(function () { notice.remove(); }, 10000);
      }
      s.unread = unread;
    }
    function refresh(s) {
      var version = ++s.version;
      s.next = Date.now() + 90000;
      request(s, '').then(function (rows) {
        if (active(s) && s.version === version) { paint(s, Array.isArray(rows) ? rows : []); }
      }).catch(function () {
        if (!active(s) || s.version !== version) { return; }
        paint(s, []);
        if (s.dialog) { s.dialog.querySelector('#' + prefix + 'List').textContent = 'Could not check requests.'; }
      });
    }
    function open(s) {
      if (!active(s) || s.dialog) { return; }
      var dialog = s.dialog = element(document.body, 'dialog', '', 'Dialog');
      dialog.setAttribute('aria-labelledby', prefix + 'Heading');
      dialog.onclose = function () { if (dialog === s.dialog) { close(s); } };
      var head = element(dialog, 'div');
      element(head, 'h2', 'Request a movie', 'Heading');
      button(head, 'Close', function () { close(s); });
      element(dialog, 'p', 'Check your library and shared movies first. Only a request you send goes to a server owner for review.');
      var form = element(dialog, 'form');
      function input(label, suffix, type) {
        var box = element(element(form, 'label', label), 'input', '', suffix);
        box.type = type; box.className = 'emby-input'; box.required = true; box.autocomplete = 'off';
        return box;
      }
      var title = input('Movie title', 'Title', 'text'); title.maxLength = 120;
      var year = input('Release year', 'Year', 'number'); year.min = 1888; year.max = new Date().getFullYear() + 5;
      var search = button(form, 'Check availability', null, 'Search'); search.type = 'submit';
      var result = element(dialog, 'div', '', 'Result'); result.setAttribute('role', 'status');
      var sequence = 0;
      form.oninput = function () { ++sequence; result.textContent = ''; search.disabled = false; };
      form.onsubmit = function (event) {
        event.preventDefault();
        var turn = ++sequence;
        var film = { Title: title.value.trim(), Year: Number(year.value) };
        search.disabled = true;
        result.textContent = 'Checking…';
        request(s, '/Search', film).then(function (answer) {
          if (!active(s) || s.dialog !== dialog || turn !== sequence) { return; }
          search.disabled = false;
          var item = guid(field(answer, 'ItemId'));
          var routes = field(answer, 'Routes') || [];
          if (item) { result.textContent = 'Already available. '; link(s, result, item); return; }
          if (field(answer, 'Existing')) { result.textContent = 'Already requested.'; refresh(s); return; }
          result.textContent = routes.length ? 'No exact match. Send the title and year to one owner:' : 'No exact match. No owners are taking requests right now.';
          routes.forEach(function (route) {
            if (guid(route)) { offer(s, result, 'Request from owner ' + guid(route).slice(0, 6), route, film); }
          });
        }).catch(function (code) {
          if (turn !== sequence) { return; }
          search.disabled = false;
          result.textContent = code === 400 ? 'Check the year and use only a movie title, not a link.' : 'Could not check availability. Try again.';
        });
      };
      element(dialog, 'h3', 'My requests');
      element(dialog, 'div', 'Checking…', 'List').setAttribute('aria-live', 'polite');
      if (dialog.showModal) { dialog.showModal(); } else { dialog.setAttribute('open', ''); }
      title.focus();
      refresh(s);
    }
    function mount(s, target) {
      if (!document.getElementById(prefix + 'Style')) {
        element(document.head, 'style', [
          '#fedMovieRequestsDialog{box-sizing:border-box;width:min(32em,94vw);max-height:90vh;overflow:auto;border:0;border-radius:var(--fed-radius);padding:1em;background:var(--fed-surface-raised);color:var(--fed-text);font-family:var(--fed-font)}',
          '#fedMovieRequestsDialog::backdrop{background:var(--fed-overlay-scrim)}',
          '#fedMovieRequestsNotice{position:fixed;inset-inline-end:1em;bottom:1em;z-index:100000;max-width:calc(100vw - 3em);white-space:normal;background:var(--fed-surface-raised);color:var(--fed-text);border:1px solid var(--fed-accent-strong)}',
          '#fedMovieRequestsDialog>div:first-child,#fedMovieRequestsList>div,#fedMovieRequestsDialog form{display:flex;flex-wrap:wrap;gap:.6em;align-items:center;justify-content:space-between;overflow-wrap:anywhere}',
          '#fedMovieRequestsDialog h2{margin:0;font-size:1.25em}#fedMovieRequestsDialog label{flex:1 1 7em}#fedMovieRequestsDialog label:first-child{flex:3 1 14em}',
          '#fedMovieRequestsDialog .emby-input{box-sizing:border-box;width:100%}#fedMovieRequestsDialog a{color:var(--fed-accent-strong)}',
          '#fedMovieRequestsDialog button{margin:.4em .2em;white-space:normal}#fedMovieRequestsList>div{padding:.5em 0}#fedMovieRequestsDialog :focus-visible{outline:2px solid var(--fed-accent-strong)}',
          '#fedMovieRequestsButton{position:relative}#fedMovieRequestsCount:not(:empty){position:absolute;inset-block-start:0;inset-inline-end:0;font-size:.7em;padding:.15em .4em;background:var(--fed-surface-raised);color:var(--fed-accent-strong);border-radius:var(--fed-radius)}'
        ].join(''), 'Style');
      }
      s.button = button(target, '', function () { open(s); }, 'Button');
      s.button.className = 'headerButton emby-button button-flat';
      s.button.title = 'Request a movie'; s.button.setAttribute('aria-label', s.button.title);
      element(s.button, 'span', 'movie').className = 'material-icons';
      s.count = element(s.button, 'span', '', 'Count'); s.count.setAttribute('role', 'status');
      s.next = 0;
    }
    return function () {
      var user = currentUserId();
      var token = getToken();
      if (session && !active(session)) {
        close(session); session.button.remove();
        if (session.notice) { session.notice.remove(); }
        if (session.search) { session.search.remove(); }
        session = null;
      }
      if (!user || !token) { return; }
      var page = document.querySelector('.searchPage:not(.hide)');
      var target = document.querySelector('.headerRight') || page;
      if (!target) { return; }
      var s = session || (session = { user: user, token: token, client: window.ApiClient, version: 0 });
      if (!s.button || !s.button.isConnected) { mount(s, target); }
      if (page && (!s.search || !page.contains(s.search))) {
        if (s.search) { s.search.remove(); }
        s.search = button(page, 'Request a movie', function () { open(s); });
        page.insertBefore(s.search, page.firstChild);
      }
      if (document.visibilityState !== 'hidden' && Date.now() >= s.next) { refresh(s); }
    };
  })();
  // End movie requests.

  function scan() {
    lastApi = window.ApiClient;
    if (lastRoute !== location.href || lastViewer !== currentUserId()) {
      lastRoute = location.href;
      lastViewer = currentUserId();
      allCardsDirty = true;
    }
    syncMovieRequests();
    if (!clientSettingsLoaded) {
      return;
    }

    injectStyle();
    hookPlaybackOverlay();
    syncVideoCopyPickers();
    badgeDetailPage();
    renderEditions();
    updateDetailPageRing();
    renderOriginFilter();
    renderFriendRows(friendFavorites);
    if (recentImports) { renderFriendRows(friendLatest); }
    renderFriendRows(friendPopular);
    injectSyncPlayMenu();
    injectPlaybackConnection();
  }

  // ---------------------------------------------------------------------
  // Playback Info panel (player menu → Playback Info): a "Federation" block
  // for friends' titles with the friend, how the stream travels, who converts
  // it and why, the link, and the hardware involved. jellyfin-web re-renders
  // the panel every second (replacing its contents), which re-runs scan(), so
  // the block is simply put back each time. The server works out what this
  // device is playing; the answer is refreshed every 10 seconds.
  // ---------------------------------------------------------------------
  var connection = { data: null, next: 0, pending: null, panel: null, item: '', viewer: '' };
  var routeTelemetry = { samples: [], pending: false, waitingSince: 0, started: false };

  function telemetryResourceMatches(name, data) {
    if (!name || !data || !data.serverId || !data.remoteItemId) { return false; }
    var url = String(name).toLowerCase().replace(/-/g, '');
    var remote = String(data.remoteItemId).toLowerCase().replace(/-/g, '');
    var server = String(data.serverId).toLowerCase().replace(/-/g, '');
    if (url.indexOf(remote) < 0) { return false; }
    if (data.route === 'relay') {
      return url.indexOf('/plugins/federation/stream') >= 0 && url.indexOf('serverid=' + server) >= 0;
    }
    if (data.route === 'direct-link') {
      return url.indexOf('/directlink/' + server + '/') >= 0;
    }
    return url.indexOf('/plugins/federation/directstream/') >= 0 || url.indexOf('/plugins/federation/peer/play/') >= 0;
  }

  function observeRoutePerformance(entries) {
    var data = connection.data;
    if (!data || !data.federated) { return; }
    entries.forEach(function (entry) {
      if (!telemetryResourceMatches(entry.name, data)) { return; }
      var bytes = Number(entry.encodedBodySize || 0);
      var duration = Number(entry.duration || 0);
      if (bytes >= 65536 && bytes <= 1000000000 && duration >= 250 && duration <= 300000) {
        routeTelemetry.samples.push({ bytes: bytes, durationMs: duration });
      }
    });
    routeTelemetry.samples = routeTelemetry.samples.slice(-50);
  }

  function videoRouteHealth() {
    var video = document.querySelector('video');
    var buffered = null;
    if (video && isFinite(video.currentTime)) {
      for (var i = 0; i < video.buffered.length; i++) {
        if (video.buffered.start(i) <= video.currentTime + 0.05 && video.buffered.end(i) > video.currentTime) {
          buffered = Math.max(0, video.buffered.end(i) - video.currentTime);
          break;
        }
      }
    }
    var quality = video && typeof video.getVideoPlaybackQuality === 'function' ? video.getVideoPlaybackQuality() : null;
    return {
      stalled: !!routeTelemetry.waitingSince,
      bufferedSeconds: buffered,
      droppedFrames: quality && isFinite(quality.droppedVideoFrames) ? quality.droppedVideoFrames : null,
      totalFrames: quality && isFinite(quality.totalVideoFrames) ? quality.totalVideoFrames : null
    };
  }

  function flushRouteTelemetry() {
    var data = connection.data;
    if (!data || !data.federated || routeTelemetry.pending) { return Promise.resolve(); }
    var samples = routeTelemetry.samples.splice(0);
    var health = videoRouteHealth();
    if (!samples.length && !health.stalled && health.bufferedSeconds == null && health.droppedFrames == null) { return Promise.resolve(); }
    var body = {
      itemId: data.itemId, serverId: data.serverId, route: data.route,
      bytes: samples.length ? samples.reduce(function (sum, sample) { return sum + sample.bytes; }, 0) : null,
      durationMs: samples.length ? samples.reduce(function (sum, sample) { return sum + sample.durationMs; }, 0) : null,
      stalled: health.stalled, bufferedSeconds: health.bufferedSeconds,
      droppedFrames: health.droppedFrames, totalFrames: health.totalFrames
    };
    routeTelemetry.pending = true;
    return federationFetch('/Plugins/Federation/Playback/Metrics', {
      method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
    }).catch(function () {
      if (connection.data === data) { routeTelemetry.samples = samples.concat(routeTelemetry.samples).slice(-50); }
    }).then(function () { routeTelemetry.pending = false; });
  }

  function startRouteTelemetry() {
    if (routeTelemetry.started) { return; }
    routeTelemetry.started = true;
    if (typeof window.PerformanceObserver === 'function') {
      try {
        var observer = new window.PerformanceObserver(function (list) { observeRoutePerformance(list.getEntries()); });
        observer.observe({ type: 'resource', buffered: true });
        routeTelemetry.observer = observer;
      } catch (_) { /* Browser timing is optional; no measurement is reported without it. */ }
    }
    // Scrubbing and pausing are player actions, not evidence of a slow route.
    document.addEventListener('waiting', function (event) {
      var video = event.target;
      if (video.tagName === 'VIDEO' && !video.seeking && !video.paused && video.currentTime > 0) routeTelemetry.waitingSince = Date.now();
    }, true);
    ['playing', 'seeking', 'pause', 'ended', 'emptied'].forEach(function (type) {
      document.addEventListener(type, function (event) {
        if (event.target.tagName === 'VIDEO') routeTelemetry.waitingSince = 0;
      }, true);
    });
    window.setInterval(flushRouteTelemetry, 15000);
  }

  window.__federationRouteTelemetry = {
    flush: flushRouteTelemetry,
    matches: telemetryResourceMatches,
    observe: observeRoutePerformance,
    samples: routeTelemetry.samples
  };

  function clearPlaybackConnection() {
    var pending = connection.pending;
    connection.pending = null;
    if (pending) {
      clearTimeout(pending.timer);
      if (pending.controller) { pending.controller.abort(); }
    }
    if (connection.panel) {
      var existing = connection.panel.querySelector('.federation-stats');
      if (existing) { existing.remove(); }
    }
    connection.panel = null;
    connection.next = 0;
    connection.data = null;
    routeTelemetry.samples.length = 0;
    routeTelemetry.waitingSince = 0;
  }

  function injectPlaybackConnection() {
    startRouteTelemetry();
    var stats = document.querySelector('.playerStats:not(.hide) .playerStats-stats');
    var viewer = currentUserId();
    if (connection.viewer !== viewer || connection.panel !== stats) {
      clearPlaybackConnection();
      connection.viewer = viewer;
      connection.panel = stats;
    }
    if (!stats) { return; }
    if (!sessionToken || sessionToken !== getToken()) { clearPlaybackConnection(); return; }

    if (!connection.pending && Date.now() >= connection.next) {
      var request = connection.pending = {
        epoch: sessionEpoch,
        controller: window.AbortController ? new window.AbortController() : null
      };
      var options = { credentials: 'same-origin', cache: 'no-store' };
      if (request.controller) { options.signal = request.controller.signal; }
      request.timer = setTimeout(function () {
        if (request !== connection.pending) { return; }
        clearPlaybackConnection();
        connection.panel = stats;
        connection.next = Date.now() + 2000;
      }, 8000);
      federationFetch('/Plugins/Federation/Playback/Connection', options)
        .then(function (res) { return res.ok ? res.json() : null; })
        .catch(function () { return null; })
        .then(function (data) {
          if (request !== connection.pending) { return; }
          clearTimeout(request.timer);
          connection.pending = null;
          if (request.epoch !== sessionEpoch || getToken() !== sessionToken || viewer !== currentUserId()
              || !stats.isConnected || stats.closest('.playerStats.hide')) { clearPlaybackConnection(); return; }
          // The server can still be reporting the previous episode during startup.
          if (data && connection.item && data.itemId && normalizeId(data.itemId) !== connection.item) { data = null; }
          var old = connection.data;
          if (old && (!data || old.itemId !== data.itemId || old.serverId !== data.serverId
              || old.route !== data.route || old.playSessionId !== data.playSessionId)) {
            routeTelemetry.samples.length = 0;
          }
          connection.next = Date.now() + (data ? 10000 : 2000);
          connection.data = data;
          renderPlaybackConnection(stats);
        });
    }
    renderPlaybackConnection(stats);
  }

  function playbackConnectionRows(data) {
    if (!data || !data.federated) {
      return null;
    }

    var copy = data.route === 'friend-converts' && data.copyPlay;
    var rows = [['Friend', data.friend], ['Playback', copy ? 'Repackaged stream' : data.playMethod || 'Unknown'],
      ['Route', data.routeText || 'Transport not confirmed'], ['Conversion', copy ? 'None · original audio and video' : data.conversion || 'Unknown']];
    function formatFormat(container, video, audio, bitrate) {
      var codecs = [container, video, audio].filter(function (value) { return !!value; }).join(' / ');
      if (typeof bitrate === 'number' && bitrate > 0) {
        codecs += (codecs ? ' · ' : '') + (bitrate / 1000000).toFixed(bitrate < 10000000 ? 1 : 0) + ' Mbps';
      }
      return codecs;
    }
    var original = formatFormat(data.originalContainer, data.originalVideoCodec, data.originalAudioCodec, data.originalBitrate);
    var delivered = formatFormat(data.deliveredContainer, data.deliveredVideoCodec, data.deliveredAudioCodec, data.deliveredBitrate);
    if (original) { rows.push(['Original', original]); }
    if (delivered) { rows.push(['Delivered', delivered]); }
    if (!copy && data.transcodeReasons && data.transcodeReasons !== '0') { rows.push(['Conversion reason', data.transcodeReasons]); }
    if (data.placement) { rows.push(['Placement reason', data.placement]); }
    if (typeof data.latencyMs === 'number') { rows.push(['Round trip', Math.round(data.latencyMs) + ' ms']); }
    if (Number.isFinite(data.linkMbps) && data.linkMbps > 0) { rows.push(['Between servers', data.linkMbps.toFixed(data.linkMbps < 10 ? 1 : 0) + ' Mbps']); }
    if (Number.isFinite(data.routeMbps) && data.routeMbps > 0) { rows.push(['Player route speed', data.routeMbps.toFixed(data.routeMbps < 10 ? 1 : 0) + ' Mbps' + (typeof data.routeMeasurementAgeSeconds === 'number' ? ' · ' + data.routeMeasurementAgeSeconds + 's old' : '')]); }
    if (typeof data.routeBufferedSeconds === 'number') { rows.push(['Buffered ahead', data.routeBufferedSeconds.toFixed(1) + 's']); }
    if (typeof data.routeDroppedFrames === 'number' && typeof data.routeTotalFrames === 'number' && data.routeTotalFrames > 0) { rows.push(['Dropped frames', data.routeDroppedFrames + ' / ' + data.routeTotalFrames]); }
    if (data.speedNote) { rows.push(['Speed test', data.speedNote]); }
    if (data.directLink) { rows.push(['Direct link', data.directLink]); }
    if (typeof data.capMbps === 'number') { rows.push(['Bitrate cap', data.capMbps + ' Mbps']); }
    if (data.friendHardware) { rows.push([data.route === 'friend-converts' && !copy ? data.friend + ' converts with' : 'Friend hardware', data.friendHardware]); }
    if (data.thisServerHardware) { rows.push(['This server converts with', data.thisServerHardware]); }
    if (data.alsoOn && data.alsoOn.length) { rows.push(['Also on', data.alsoOn.join(', ')]); }
    if (data.selection) { rows.push(['Why this copy', data.selection]); }
    return rows;
  }

  // Only draw observed legs. A direct stream never travels over the
  // inter-server link, even when that link has a recent speed sample.
  function appendRouteDiagram(block, data) {
    var via = data.route === 'relay' || data.route === 'converted-here'
      || (data.route === 'friend-converts' && data.viaHomeLink === true);
    if (!via && data.route !== 'direct' && data.route !== 'friend-converts') { return; }
    var diagram = document.createElement('div');
    diagram.className = 'federation-route';
    diagram.setAttribute('role', 'group');
    diagram.setAttribute('aria-label', 'Stream from friend to player');
    diagram.setAttribute('dir', 'ltr');
    function add(parent, tag, text) {
      var el = document.createElement(tag);
      el.textContent = text;
      parent.appendChild(el);
      return el;
    }
    function stop(name, action) {
      if (diagram.children.length) {
        var hop = add(diagram, 'span', '→');
        hop.setAttribute('aria-hidden', 'true');
        hop.className = 'federation-route-hop';
      }
      var card = add(diagram, 'div', '');
      card.className = 'federation-route-stop';
      add(card, 'strong', name);
      if (action) { add(card, 'small', action); }
      return card;
    }
    function speed(card, value) {
      if (Number.isFinite(value) && value > 0) {
        add(card, 'small', value.toFixed(value < 10 ? 1 : 0) + ' Mbps measured');
      } else {
        add(card, 'small', 'Speed not measured');
      }
    }
    stop(data.friend || 'Friend', data.route === 'friend-converts'
      ? (data.copyPlay ? 'Repackages without conversion' : 'Converts for this player') : 'Original file');
    if (via) {
      var local = stop('This server', data.route === 'converted-here' ? 'Converts here'
        : data.viaHomeLink ? 'Relays over the home network' : 'Relays unchanged');
      speed(local, data.linkMbps);
    }
    var player = stop('This player', Number.isFinite(data.routeBufferedSeconds) && data.routeBufferedSeconds >= 0
      ? data.routeBufferedSeconds.toFixed(1) + ' s buffered' : (via ? 'From this server' : 'From the friend'));
    speed(player, data.routeMbps);
    block.appendChild(diagram);
  }

  // Use only this play's measurements. A network rate alone is not
  // evidence of buffering, and a conversion alone is not an error.
  function playbackAdvice(data) {
    var reason = String(data.transcodeReasons || '');
    var rate = data.deliveredBitrate || (data.route === 'direct' || data.route === 'relay' ? data.originalBitrate : 0);
    if (data.routeBufferedSeconds >= 0 && Number.isFinite(data.routeBufferedSeconds) && data.routeBufferedSeconds < 2
        && Number.isFinite(data.routeMbps) && data.routeMbps > 0 && data.routeMbps * 1000000 < rate
        && Number.isFinite(data.routeMeasurementAgeSeconds) && data.routeMeasurementAgeSeconds <= 30) {
      return 'The buffer is low and the last measured speed is below the video bitrate. Try a lower quality or another version.';
    }
    if (data.routeTotalFrames >= 120 && data.routeDroppedFrames / data.routeTotalFrames > .04) {
      return 'This device is dropping frames. Try a lower resolution or a more compatible video format.';
    }
    if (data.copyPlay) { return 'Your player needs a different container. The original picture and sound are preserved.'; }
    if (/Subtitle/i.test(reason)) { return 'The selected subtitles need conversion. Try a text subtitle track if available.'; }
    if (/AudioCodec|AudioChannels|AudioProfile/i.test(reason)) { return 'This player needs different audio. Try a compatible track in the Audio menu.'; }
    if (/VideoCodec|VideoProfile|VideoLevel|VideoRange|VideoBitDepth/i.test(reason)) {
      return 'This player needs a different video format. A compatible version may play without conversion.';
    }
    if (/Bitrate/i.test(reason)) { return 'The original exceeds a bitrate limit. The player requested a smaller stream.'; }
    return '';
  }

  function renderPlaybackConnection(stats) {
    var existing = stats.querySelector('.federation-stats');
    var rows = playbackConnectionRows(connection.data);
    if (!rows) {
      if (existing) { existing.parentNode.removeChild(existing); }
      return;
    }

    var advice = playbackAdvice(connection.data);
    var signature = JSON.stringify([rows, connection.data.route, connection.data.copyPlay, connection.data.viaHomeLink, advice]);
    if (existing && existing.getAttribute('data-signature') === signature) {
      return;
    }

    // Same classes as jellyfin-web's own sections, so it looks native.
    var block = document.createElement('div');
    block.className = 'federation-stats';
    block.setAttribute('data-signature', signature);
    function row(label, value, header) {
      var line = document.createElement('div');
      line.className = header ? 'playerStats-stat playerStats-stat-header' : 'playerStats-stat';
      var l = document.createElement('div');
      l.className = 'playerStats-stat-label';
      l.textContent = label;
      var v = document.createElement('div');
      v.className = 'playerStats-stat-value';
      v.textContent = value || '';
      line.appendChild(l);
      line.appendChild(v);
      block.appendChild(line);
    }

    row('Federation', '', true);
    appendRouteDiagram(block, connection.data);
    if (advice) {
      var tip = document.createElement('div');
      tip.className = 'federation-doctor';
      tip.textContent = advice;
      block.appendChild(tip);
    }
    rows.forEach(function (r) { row(r[0], r[1], false); });
    if (existing) {
      existing.parentNode.replaceChild(block, existing);
    } else {
      stats.appendChild(block);
    }
  }

  var scheduled = false;
  var needsPageScan = false;
  function queueFrame(page) {
    needsPageScan = needsPageScan || page;
    if (scheduled || document.visibilityState === 'hidden') { return; }
    scheduled = true;
    requestAnimationFrame(function () {
      scheduled = false;
      if (!window.document || document.visibilityState === 'hidden') { return; }
      var refresh = needsPageScan;
      needsPageScan = false;
      if (refresh) { scan(); }
      else if (clientSettingsLoaded) { applyOriginVisibility(); }
    });
  }

  function scheduleScan() { queueFrame(true); }

  function contextChanged() {
    return lastApi !== window.ApiClient || lastRoute !== location.href || lastViewer !== currentUserId()
      || lastOrigin !== (originFilterActive() ? getOriginFilter() : 'all');
  }

  var pageParts = '.page,.pageTabContent,.itemsContainer,.headerRight,.trackSelections,.itemMiscInfo-primary,.itemMiscInfo,' +
    '.btnMoreCommands,.itemsViewSettingsContainer,.btnFilter,.padded-left.padded-right,.syncPlayGroupMenu,.playerStats,.playerStats-stats,' +
    '.detailImageContainer,.itemDetailImage,.detailPageImageContainer,#homeTab,#favoritesTab';
  var gridParts = CARD_SELECTOR + ',.itemsContainer';
  function collectNode(el) {
    if (el.classList.contains('itemsContainer')) { dirtyContainers.add(el); }
    else { dirtyCards.add(el); }
  }

  function onPageMutations(records) {
    if (!window.document) { return; }
    if (document.visibilityState === 'hidden') {
      allCardsDirty = true;
      dirtyCards.clear();
      dirtyContainers.clear();
      return;
    }
    var refresh = contextChanged();
    var passive = standardGrid();
    records.forEach(function (record) {
      var parent = record.target;
      if (record.type === 'attributes') {
        if (parent.classList.contains('card') || parent.classList.contains('listItem')) {
          if (!passive && (record.attributeName === 'data-id' || !parent.__fedCard)) { dirtyCards.add(parent); }
        } else if (parent.matches('.page,.pageTabContent,.playerStats,#homeTab,#favoritesTab')) { refresh = true; }
        return;
      }
      if (!passive && parent.classList.contains('itemsContainer') && record.removedNodes.length) { dirtyContainers.add(parent); }
      if (!passive && record.removedNodes.length && parent.matches('.cardImageContainer,.listItemImage')) {
        // The web client can repaint the inside of existing artwork.
        var repainted = parent.closest(CARD_SELECTOR);
        if (repainted) { dirtyCards.add(repainted); }
      }
      if (parent.closest('.trackSelections,.playerStats-stats,.syncPlayGroupMenu')) { refresh = true; }
      record.addedNodes.forEach(function (node) {
        if (node.nodeType !== 1) { return; }
        if (node.matches(CARD_SELECTOR)) { if (!passive) { dirtyCards.add(node); } return; }
        if (!passive && node.classList.contains('itemsContainer')) { dirtyContainers.add(node); }
        if (!passive && node.childElementCount) { node.querySelectorAll(gridParts).forEach(collectNode); }
        if (!refresh && (node.matches(pageParts) || (node.childElementCount && node.querySelector(pageParts)))) { refresh = true; }
        if (!passive && (node.matches('.cardImageContainer,.listItemImage') || (node.childElementCount && node.querySelector('.cardImageContainer,.listItemImage')))) {
          var card = parent.closest(CARD_SELECTOR);
          if (card) { dirtyCards.add(card); }
        }
      });
      if (!refresh) {
        refresh = Array.prototype.some.call(record.removedNodes, function (node) {
          return node.nodeType === 1 && (node.matches(pageParts) || (node.childElementCount && node.querySelector(pageParts)));
        });
      }
    });
    if (refresh || dirtyCards.size || dirtyContainers.size) { queueFrame(refresh); }
  }

  // Route changes may use pushState without inserting elements. Keep
  // time-based updates for visible feeds and playback independent of grids.
  var nextMaintenance = Date.now() + 10000;
  function checkVisiblePage() {
    if (!window.document || document.visibilityState === 'hidden') { return; }
    var now = Date.now();
    if (contextChanged()) { scheduleScan(); return; }
    if (connection.panel && !connection.pending && now >= connection.next) { injectPlaybackConnection(); }
    if (now >= nextMaintenance) {
      nextMaintenance = now + 10000;
      syncMovieRequests();
      if (editionView && now >= editionView.expires) { renderEditions(); }
      [friendFavorites, friendPopular, friendLatest].forEach(function (feed) {
        if (feed !== friendLatest || recentImports) {
          if (!feed.request && (!feed.next || now >= feed.next)) { renderFriendRows(feed); }
        }
      });
    }
  }

  // ---------------------------------------------------------------------
  // Watch parties with friends
  //
  // Extra entries in jellyfin-web's own SyncPlay group menu (the people icon at
  // the top): "New group with friends" next to "New group", and "Invite
  // friends" / "Shared with friends" once in a group. Friends' parties need no
  // entry here: the server lists them in the menu itself and joining works
  // like any group. Entries carry an empty data-id so the menu's own handler
  // just closes it (an unknown id would be treated as a group to join).
  // ---------------------------------------------------------------------
  var partyNotice = null;

  function notifyParty(text) {
    if (!partyNotice) {
      partyNotice = document.createElement('div');
      partyNotice.className = 'federation-party-notice';
      partyNotice.setAttribute('role', 'status');
      document.body.appendChild(partyNotice);
    }

    partyNotice.textContent = text;
    partyNotice.setAttribute('data-show', '1');
    clearTimeout(partyNotice.hideTimer);
    partyNotice.hideTimer = setTimeout(function () { partyNotice.setAttribute('data-show', '0'); }, 5000);
  }

  function partyRequest(path, body) {
    return federationFetch(path, {
      method: body === undefined ? 'GET' : 'POST',
      credentials: 'same-origin',
      headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body)
    }).then(function (res) {
      return res.json().catch(function () { return {}; }).then(function (data) { return { ok: res.ok, data: data || {} }; });
    });
  }

  function currentGroupId(title) {
    if (!window.ApiClient || typeof window.ApiClient.getSyncPlayGroups !== 'function') {
      return Promise.resolve(null);
    }

    return Promise.resolve(window.ApiClient.getSyncPlayGroups())
      .then(function (res) { return res && typeof res.json === 'function' ? res.json() : res; })
      .then(function (groups) {
        var match = (groups || []).filter(function (g) { return g.GroupName === title; });
        return match.length === 1 ? match[0].GroupId : null;
      })
      .catch(function () { return null; });
  }

  function injectSyncPlayMenu() {
    var sheet = document.querySelector('.syncPlayGroupMenu');
    var scroller = sheet && sheet.querySelector('.actionSheetScroller');
    if (!scroller || scroller.getAttribute('data-federation-party') === '1') {
      return;
    }

    scroller.setAttribute('data-federation-party', '1');
    var newGroup = scroller.querySelector('[data-id="new-group"]');
    var leave = scroller.querySelector('[data-id="leave-group"]');
    if (!newGroup && !leave) {
      return;
    }

    if (newGroup) {
      partyRequest('/Plugins/Federation/Party/Status/00000000000000000000000000000000').then(function (status) {
        if (!status.ok || !status.data.canHost || !newGroup.isConnected) {
          return;
        }

        var item = makeActionSheetItem('groups', 'New group with friends', '', function () {
          partyRequest('/Plugins/Federation/Party', {}).then(function (result) {
            notifyParty(result.data.message || (result.ok ? 'Friends can join from their group list.' : 'The watch party could not be started.'));
          });
        });
        item.classList.add('federation-party-item');
        newGroup.parentNode.insertBefore(item, newGroup.nextSibling);
      });
      return;
    }

    var titleEl = sheet.querySelector('.actionSheetTitle');
    var title = titleEl ? titleEl.textContent : '';
    currentGroupId(title).then(function (groupId) {
      if (!groupId || !leave.isConnected) {
        return null;
      }

      return partyRequest('/Plugins/Federation/Party/Status/' + encodeURIComponent(groupId)).then(function (status) {
        if (!status.ok || !leave.isConnected) {
          return;
        }

        var item;
        if (status.data.shared) {
          var friends = (status.data.friends || []).join(', ');
          item = makeActionSheetItem('groups', status.data.hostedHere
            ? (friends ? 'Watching with ' + friends : 'Shared with friends')
            : 'Hosted by ' + (friends || 'a friend'), '', function () {});
        } else if (status.data.canHost) {
          item = makeActionSheetItem('groups', 'Invite friends', '', function () {
            partyRequest('/Plugins/Federation/Party/Share', { GroupId: groupId }).then(function (result) {
              notifyParty(result.data.message || (result.ok ? 'Friends can join from their group list.' : 'Could not invite friends.'));
            });
          });
        }

        if (item) {
          item.classList.add('federation-party-item');
          leave.parentNode.insertBefore(item, leave);
        }
      });
    });
  }

  // ---------------------------------------------------------------------
  // Friends' favorites
  //
  // Below the Favorites tab's own sections, one row per friend: "Favorites on
  // <friend>", the titles that friend's users favorited (never who). The
  // server only lists titles this viewer can open here, so every card plays
  // like any other. Built from jellyfin-web's own section/heading classes;
  // the row scrolls sideways like the native ones.
  // ---------------------------------------------------------------------
  var FRIEND_FAVORITES_TTL_MS = 5 * 60 * 1000;
  var friendFavorites = { tab: 'favoritesTab', host: 'federation-friend-favorites', endpoint: 'FriendFavorites', ttl: FRIEND_FAVORITES_TTL_MS };
  var friendLatest = { tab: 'homeTab', host: 'federation-friend-latest', ttl: 60000 };
  var friendPopular = { tab: 'homeTab', host: 'federation-friend-popular', endpoint: 'FriendPopular', ttl: 10 * 60 * 1000 };

  function escapeHtml(value) {
    return String(value == null ? '' : value)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }

  function currentUserId() {
    try {
      if (window.ApiClient && typeof window.ApiClient.getCurrentUserId === 'function') {
        return window.ApiClient.getCurrentUserId() || '';
      }
    } catch (e) { /* not signed in yet */ }
    return '';
  }

  function favoriteCardShape(item) {
    if (item.Type === 'Episode' || item.Type === 'Video' || item.Type === 'MusicVideo') { return 'backdrop'; }
    if (item.Type === 'Audio' || item.Type === 'MusicAlbum') { return 'square'; }
    return 'portrait';
  }

  function favoriteImageUrl(item, shape) {
    var tag = item.ImageTags && item.ImageTags.Primary;
    if (!tag || !window.ApiClient || typeof window.ApiClient.getScaledImageUrl !== 'function') {
      return '';
    }

    return window.ApiClient.getScaledImageUrl(item.Id, {
      type: 'Primary',
      tag: tag,
      maxHeight: shape === 'portrait' ? 360 : 240,
      quality: 90
    });
  }

  function favoriteIndicators(item) {
    var data = item.UserData || {};
    var count = item.MediaSourceCount;
    var html = Number.isSafeInteger(count) && count > 1
      ? '<span class="federation-fav-state federation-fav-count" title="' + count + ' versions" aria-label="' + count + ' versions">' + count + '</span>' : '';
    if (data.Played === true) {
      return html + '<span class="federation-fav-state" title="Played" aria-label="Played">✓</span>';
    }

    var percent = data.PlayedPercentage;
    if (!Number.isFinite(percent) && item.RunTimeTicks > 0) {
      percent = 100 * data.PlaybackPositionTicks / item.RunTimeTicks;
    }
    if (percent > 0 && percent < 100) {
      var done = Math.max(1, Math.min(99, Math.round(percent)));
      html += '<span class="federation-fav-progress" role="progressbar" aria-label="Your progress" aria-valuenow="' + done + '">'
        + '<span style="width:' + done + '%"></span></span>';
    }
    return html;
  }

  function favoriteCardHtml(item, serverId) {
    var shape = favoriteCardShape(item);
    var image = favoriteImageUrl(item, shape);
    var subtitle = item.Type === 'Episode'
      ? (item.SeriesName || '')
      : (item.Type === 'Audio' || item.Type === 'MusicAlbum')
        ? (item.AlbumArtist || (item.Artists && item.Artists[0]) || '')
        : (item.ProductionYear ? String(item.ProductionYear) : '');
    var href = '#/details?id=' + encodeURIComponent(item.Id) + (serverId ? '&serverId=' + encodeURIComponent(serverId) : '');
    return '<a class="federation-fav-card federation-fav-' + shape + '" href="' + href + '" data-id="' + escapeHtml(item.Id) + '" title="' + escapeHtml(item.Name) + '">'
      + '<span class="federation-fav-art">'
      + (image ? '<img loading="lazy" decoding="async" alt="" src="' + escapeHtml(image) + '">' : '<span class="federation-fav-noart">' + escapeHtml(item.Name) + '</span>')
      + favoriteIndicators(item) + '</span>'
      + '<span class="federation-fav-title">' + escapeHtml(item.Name) + '</span>'
      + (subtitle ? '<span class="federation-fav-sub">' + escapeHtml(subtitle) + '</span>' : '')
      + '</a>';
  }

  function friendRowsHtml(feed, sections, itemsById, serverId) {
    var favorites = feed === friendFavorites;
    return sections.map(function (section) {
      var cards = (section.itemIds || [])
        .map(function (id) { return itemsById[normalizeId(id)]; })
        .filter(Boolean)
        .map(function (item) { return favoriteCardHtml(item, serverId); });
      if (cards.length === 0) {
        return '';
      }

      return '<div class="verticalSection ' + (favorites ? 'federation-favorites-section' : 'federation-popular-section') + '" data-server-id="' + escapeHtml(section.serverId) + '">'
        + '<div class="sectionTitleContainer sectionTitleContainer-cards padded-left">'
        + '<h2 class="sectionTitle sectionTitle-cards">' + (favorites ? 'Favorites on ' : 'Popular on ') + escapeHtml(section.name) + '</h2>'
        + '</div>'
        + '<div class="federation-favorites-row padded-left padded-right">' + cards.join('') + '</div>'
        + '</div>';
    }).join('');
  }

  function clearFriendRows(feed) {
    if (feed.request) {
      clearTimeout(feed.request.timer);
      if (feed.request.controller) { feed.request.controller.abort(); }
    }
    feed.request = null;
    feed.html = '';
    feed.next = 0;
    feed.owner = null;
    document.querySelectorAll('.' + feed.host).forEach(function (el) { el.remove(); });
  }

  // Both feeds use metadata authorized by the local server. Bind each reply
  // to this account and source tab, even if the client ignores cancellation.
  function renderFriendRows(feed) {
    if (!clientSettingsLoaded || useJellyfinLayout) { return; }
    var tab = document.getElementById(feed.tab);
    if (!tab) { return; }
    var user = currentUserId();
    var token = getToken();
    var mode = getOriginFilter();
    var owner = feed.owner;
    if (!owner || owner.user !== user || owner.token !== token || owner.mode !== mode) {
      clearFriendRows(feed);
      feed.owner = owner = { user: user, token: token, mode: mode };
    }
    if (!user || !token || (!tab.classList.contains('is-active') && tab.offsetParent === null)) { return; }

    if (feed === friendLatest && (mode === 'local' || mode.indexOf('friend:') === 0)) { return; }
    var host = tab.querySelector(':scope > .' + feed.host);
    if (!host && feed.html) {
      host = document.createElement('div');
      host.className = feed.host;
      var popular = tab.querySelector(':scope > .federation-friend-popular');
      tab.insertBefore(host, feed === friendLatest ? popular : null);
    }
    if (host && host.__federationHtml !== feed.html) {
      host.innerHTML = feed.html;
      host.__federationHtml = feed.html;
    }
    if (feed.request || Date.now() < feed.next) { return; }

    var request = feed.request = { controller: window.AbortController ? new window.AbortController() : null };
    function current() {
      return feed.request === request && owner === feed.owner && getToken() === token
        && currentUserId() === user && getOriginFilter() === mode;
    }
    request.timer = setTimeout(function () {
      if (feed.request !== request) { return; }
      feed.request = null;
      feed.next = Date.now() + 30000;
      if (request.controller) { request.controller.abort(); }
    }, 25000);

    var options = { credentials: 'same-origin', cache: 'no-store' };
    if (request.controller) { options.signal = request.controller.signal; }
    // The stock Items endpoint enforces the signed-in viewer's library and
    // parental rules. It reads the local index even when a friend is slow.
    var endpoint = feed === friendLatest
      ? '/Items?Recursive=true&IncludeItemTypes=Movie,Series&SortBy=DateCreated,SortName&SortOrder=Descending,Ascending'
        + '&Limit=18&EnableTotalRecordCount=false&ImageTypeLimit=1&EnableImageTypes=Primary'
        + '&Fields=PrimaryImageAspectRatio,MediaSourceCount&federationFriends=imports&UserId=' + encodeURIComponent(user)
      : '/Plugins/Federation/' + feed.endpoint;
    federationFetch(endpoint, options)
      .then(function (res) {
        if (!res.ok) { throw new Error('Friend row unavailable'); }
        return res.json();
      })
      .then(function (data) {
        if (!current()) { return; }
        if (feed === friendLatest) {
          var recent = (data && (data.Items || data.items)) || [];
          return { items: recent.filter(function (item) {
            return item && item.Id && !unavailableIds.has(normalizeId(item.Id));
          }).slice(0, 18) };
        }
        var sections = (data && data.enabled !== false && data.sections) || [];
        var ids = new Set();
        sections.forEach(function (section) { (section.itemIds || []).forEach(function (id) { ids.add(id); }); });
        if (!ids.size || !window.ApiClient || typeof window.ApiClient.getItems !== 'function') {
          return { sections: sections, items: [] };
        }
        // Large groups can exceed the request-line limit with one Ids query.
        // Only two requests run at once. Rows are rendered in the original
        // section order, even when the second request finishes first.
        var pending = Array.from(ids);
        var position = 0;
        var found = [];
        var partial = false;
        function readNext() {
          if (!current() || position >= pending.length) { return; }
          var part = pending.slice(position, position + 96);
          position += part.length;
          return Promise.resolve().then(function () {
            if (!current()) { return; }
            return window.ApiClient.getItems(user, {
              Ids: part.join(','),
              Fields: 'PrimaryImageAspectRatio,MediaSourceCount',
              EnableUserData: true,
              EnableImageTypes: 'Primary',
              ImageTypeLimit: 1,
              EnableTotalRecordCount: false
            });
          }).then(function (result) {
            if (!current()) { return; }
            if (result && Array.isArray(result.Items)) {
              result.Items.forEach(function (item) { if (item && item.Id) { found.push(item); } });
            } else { partial = true; }
          }).catch(function () { partial = true; }).then(readNext);
        }
        return Promise.all([readNext(), readNext()]).then(function () {
          return { sections: sections, items: found, partial: partial };
        });
      })
      .then(function (result) {
        if (!current() || !result) { return; }
        var items = Object.create(null);
        result.items.forEach(function (item) { items[normalizeId(item.Id)] = item; });
        var serverId = '';
        try { serverId = window.ApiClient.serverId(); } catch (e) { /* local link */ }
        if (feed === friendLatest) {
          var title = hasFlex ? 'New from your servers' : 'New from friends';
          var cards = Object.keys(items).map(function (id) { return favoriteCardHtml(items[id], serverId); });
          feed.html = !cards.length ? '' : '<div class="verticalSection federation-latest-section">'
            + '<div class="sectionTitleContainer sectionTitleContainer-cards padded-left">'
            + '<h2 class="sectionTitle sectionTitle-cards">' + title + '</h2></div>'
            + '<div class="federation-favorites-row padded-left padded-right">' + cards.join('') + '</div></div>';
        } else {
          feed.html = friendRowsHtml(feed, result.sections, items, serverId);
        }
        feed.next = Date.now() + (result.partial ? 30000 : feed.ttl);
      })
      .catch(function () {
        if (current()) { feed.next = Date.now() + 30000; }
      })
      .then(function () {
        clearTimeout(request.timer);
        if (feed.request === request) {
          feed.request = null;
          scheduleScan();
        }
      });
  }

  // ---------------------------------------------------------------------
  // Loading bar
  //
  // A federated title can take a while to start because its first seconds have to
  // cross the friend's connection. A black screen for that long looks broken, so
  // when playback of a federated title has not started 1.5 s after the viewer
  // pressed play, a plain bar appears at the bottom with a projected countdown,
  // the reason for the wait and a fun fact. It never blocks the player controls
  // and disappears the moment video is actually playing.
  // ---------------------------------------------------------------------
  var OVERLAY_ID = 'federation-loading-overlay';
  var OVERLAY_STYLE_ID = 'federation-loading-style';
  var OVERLAY_SHOW_DELAY_MS = 1500;
  var OVERLAY_GIVE_UP_MS = 10 * 60 * 1000;
  var OVERLAY_NO_VIDEO_GIVE_UP_MS = 25 * 1000;
  var FACT_ROTATE_SECONDS = 12;
  var overlayState = null;

  function injectOverlayStyle() {
    ensureThemeTokens();
    if (document.getElementById(OVERLAY_STYLE_ID)) {
      return;
    }

    var style = document.createElement('style');
    style.id = OVERLAY_STYLE_ID;
    // Over the player: the theme's surface, text, accent and font (or a dark
    // scrim where the surface would not read over video, see deriveTokens).
    style.textContent = [
      '#' + OVERLAY_ID + '{position:fixed;left:0;right:0;bottom:0;z-index:100000;box-sizing:border-box;',
      'padding:.9em 1.4em 1.1em;background:var(--fed-osd-surface);color:var(--fed-osd-text);font-family:var(--fed-font);',
      'border-top:1px solid var(--fed-osd-border);font-size:clamp(13px,1.1vw,16px);line-height:1.4;',
      'pointer-events:none;}',
      '#' + OVERLAY_ID + ' .fl-bar{height:4px;background:var(--fed-osd-track);border-radius:var(--fed-radius-pill);overflow:hidden;margin-bottom:.6em;}',
      '#' + OVERLAY_ID + ' .fl-fill{height:100%;width:0;background:var(--fed-osd-accent);border-radius:inherit;transition:width .9s linear;}',
      '#' + OVERLAY_ID + ' .fl-fill.fl-indeterminate{width:30%;animation:fl-slide 1.4s ease-in-out infinite;}',
      '#' + OVERLAY_ID + ' .fl-time{font-weight:600;font-variant-numeric:tabular-nums;}',
      '#' + OVERLAY_ID + ' .fl-reason,#' + OVERLAY_ID + ' .fl-fact{color:var(--fed-osd-text-muted);}',
      '#' + OVERLAY_ID + ' .fl-fact{margin-top:.35em;font-style:italic;}',
      '@keyframes fl-slide{0%{margin-left:-30%}100%{margin-left:100%}}',
      '@media (prefers-reduced-motion:reduce){#' + OVERLAY_ID + ' .fl-fill{transition:none}#' + OVERLAY_ID + ' .fl-fill.fl-indeterminate{animation:none;width:100%;opacity:.5}}'
    ].join('');
    document.head.appendChild(style);
  }

  function formatWait(seconds) {
    seconds = Math.max(0, Math.round(seconds));
    if (seconds < 60) {
      return seconds + ' s';
    }

    var minutes = Math.floor(seconds / 60);
    var rest = seconds % 60;
    return minutes + ' min' + (rest ? ' ' + rest + ' s' : '');
  }

  function playingVideoElement() {
    var video = document.querySelector('video');
    return !!(video && !video.paused && video.currentTime > 0 && video.readyState >= 3);
  }

  function stopLoadingOverlay() {
    var state = overlayState;
    overlayState = null;
    if (!state) {
      return;
    }

    state.cancelled = true;
    if (state.showTimer) {
      clearTimeout(state.showTimer);
    }

    if (state.tickTimer) {
      clearInterval(state.tickTimer);
    }

    var node = document.getElementById(OVERLAY_ID);
    if (node && node.parentNode) {
      node.parentNode.removeChild(node);
    }
  }

  function renderOverlayFrame(state) {
    var node = document.getElementById(OVERLAY_ID);
    if (!node) {
      return;
    }

    var elapsed = (Date.now() - state.startedAt) / 1000;
    var time = node.querySelector('.fl-time');
    var fill = node.querySelector('.fl-fill');
    if (state.seconds != null) {
      var remaining = state.seconds - elapsed;
      time.textContent = remaining > 0
        ? 'Starting in about ' + formatWait(remaining)
        : 'Almost there - this is taking longer than projected';
      fill.classList.remove('fl-indeterminate');
      fill.style.width = Math.min(95, Math.max(3, (elapsed / state.seconds) * 100)) + '%';
    } else {
      time.textContent = 'Getting things ready... ' + formatWait(elapsed);
      fill.classList.add('fl-indeterminate');
    }

    node.querySelector('.fl-reason').textContent = state.reason || '';
  }

  function loadFunFact(state) {
    federationFetch('/Plugins/Federation/FunFact', { credentials: 'same-origin' })
      .then(function (res) { return res.ok ? res.json() : null; })
      .then(function (data) {
        var node = document.getElementById(OVERLAY_ID);
        if (!data || !data.text || !node || overlayState !== state) {
          return;
        }

        node.querySelector('.fl-fact').textContent = 'Fun fact: ' + data.text;
      })
      .catch(function () { /* the bar simply has no fact line */ });
  }

  function showLoadingOverlay(state) {
    if (overlayState !== state || document.getElementById(OVERLAY_ID)) {
      return;
    }

    if (playingVideoElement()) {
      stopLoadingOverlay();
      return;
    }

    injectOverlayStyle();
    var node = document.createElement('div');
    node.id = OVERLAY_ID;
    node.className = 'federation-loading-overlay';
    node.innerHTML = '<div class="fl-bar"><div class="fl-fill"></div></div>'
      + '<div class="fl-time"></div><div class="fl-reason"></div><div class="fl-fact"></div>';
    document.body.appendChild(node);
    renderOverlayFrame(state);
    loadFunFact(state);
  }

  function tickLoadingOverlay(state) {
    if (overlayState !== state) {
      return;
    }

    var elapsedMs = Date.now() - state.startedAt;
    var hasVideo = !!document.querySelector('video');
    if (hasVideo) {
      state.seenVideo = true;
    }

    // Playing, abandoned (the player was closed), never started, or simply too long.
    if (playingVideoElement()
      || (state.seenVideo && !hasVideo)
      || (!state.seenVideo && elapsedMs > OVERLAY_NO_VIDEO_GIVE_UP_MS)
      || elapsedMs > OVERLAY_GIVE_UP_MS) {
      stopLoadingOverlay();
      return;
    }

    renderOverlayFrame(state);
    var elapsedSeconds = Math.floor(elapsedMs / 1000);
    if (document.getElementById(OVERLAY_ID) && elapsedSeconds > 0 && elapsedSeconds % FACT_ROTATE_SECONDS === 0) {
      loadFunFact(state);
    }
  }

  function startLoadingOverlay(rawId) {
    if (!loadingOverlayEnabled) {
      return;
    }

    var id = normalizeId(rawId);
    if (!id || !federatedIds.has(id)) {
      return;
    }

    // jellyfin-web asks for playback info more than once per play; keep the bar
    // (and its countdown) rather than restarting it.
    if (overlayState && overlayState.id === id) {
      return;
    }

    stopLoadingOverlay();
    var state = { id: id, startedAt: Date.now(), seconds: null, reason: '', cancelled: false, seenVideo: false };
    overlayState = state;
    state.showTimer = setTimeout(function () { showLoadingOverlay(state); }, OVERLAY_SHOW_DELAY_MS);
    state.tickTimer = setInterval(function () { tickLoadingOverlay(state); }, 1000);

    loadStartEstimate(state, 0);
  }

  // The first answer usually comes before the server has chosen how to play
  // the title; when it copies the picture and fixes the sound, a later answer
  // says so (with its own estimate), so keep asking while the bar is up.
  var ESTIMATE_POLL_MS = 2500;
  var ESTIMATE_POLLS = 24;

  function loadStartEstimate(state, poll) {
    federationFetch('/Plugins/Federation/StartEstimate/' + state.id, { credentials: 'same-origin' })
      .then(function (res) { return res.ok ? res.json() : null; })
      .then(function (data) {
        if (overlayState !== state) {
          return;
        }

        if (data && data.federated !== false && (poll === 0 || data.soundHelp === true)) {
          var elapsed = (Date.now() - state.startedAt) / 1000;
          if (typeof data.seconds === 'number') {
            // Sound-help estimates count from now; the bar counts from its start.
            state.seconds = data.soundHelp === true ? elapsed + data.seconds : data.seconds;
          } else {
            state.seconds = null;
          }

          state.reason = typeof data.reason === 'string' ? data.reason : '';
          state.soundHelp = data.soundHelp === true;
          renderOverlayFrame(state);
        }

        if (data && data.federated !== false && poll < ESTIMATE_POLLS && !playingVideoElement()) {
          setTimeout(function () {
            if (overlayState === state && !state.cancelled) {
              loadStartEstimate(state, poll + 1);
            }
          }, ESTIMATE_POLL_MS);
        }
      })
      .catch(function () { /* the bar still shows, just without a projection */ });
  }

  // ---------------------------------------------------------------------
  // "Playing from <server>" chip
  //
  // Streaming services briefly show a content rating when a title starts and
  // whenever the controls come up; this is the same idea, but it names the
  // server the title is actually playing from. The name comes from the catalog
  // map first (no request) and is then confirmed against Playback/Connection,
  // so a title available on several servers names the one really in use.
  // ---------------------------------------------------------------------
  var SERVER_LABEL_ID = 'federation-server-label';
  var SERVER_LABEL_STYLE_ID = 'federation-server-label-style';
  var SERVER_LABEL_VISIBLE_MS = 4000;
  var SERVER_LABEL_THROTTLE_MS = 900;
  var serverLabelState = { itemId: null, name: '', hideTimer: null, lastTrigger: 0, nameRequestedFor: null };

  function injectServerLabelStyle() {
    ensureThemeTokens();
    if (document.getElementById(SERVER_LABEL_STYLE_ID)) {
      return;
    }

    var style = document.createElement('style');
    style.id = SERVER_LABEL_STYLE_ID;
    // Drawn like the player's own on-screen text: the theme's font, rounded
    // like its OSD buttons, on the theme's surface where that reads over
    // video (light theme: light chip, dark text), else on a dark scrim.
    style.textContent = [
      '#' + SERVER_LABEL_ID + '{position:fixed;top:4.5em;right:1.2em;z-index:100000;box-sizing:border-box;',
      'max-width:70vw;padding:.4em .95em;border-radius:var(--fed-radius-pill);background:var(--fed-osd-surface);color:var(--fed-osd-text);',
      'border:1px solid var(--fed-osd-border);box-shadow:var(--fed-osd-shadow);font-family:var(--fed-font);font-weight:500;',
      'font-size:clamp(12px,1vw,15px);line-height:1.4;pointer-events:none;text-align:right;',
      'white-space:nowrap;overflow:hidden;text-overflow:ellipsis;animation:federation-label-in .18s ease-out;}',
      '@keyframes federation-label-in{from{opacity:0}to{opacity:1}}',
      '@media (prefers-reduced-motion:reduce){#' + SERVER_LABEL_ID + '{animation:none}}'
    ].join('');
    document.head.appendChild(style);
  }

  function hideServerLabel() {
    if (serverLabelState.hideTimer) {
      clearTimeout(serverLabelState.hideTimer);
      serverLabelState.hideTimer = null;
    }

    var node = document.getElementById(SERVER_LABEL_ID);
    if (node && node.parentNode) {
      node.parentNode.removeChild(node);
    }
  }

  function notePlaybackItem(rawId) {
    var id = normalizeId(rawId);
    if (id !== connection.item) {
      clearPlaybackConnection();
      connection.item = id;
      scheduleScan();
    }
    if (!id || !federatedIds.has(id)) {
      if (serverLabelState.itemId) {
        serverLabelState.itemId = null;
        serverLabelState.name = '';
        hideServerLabel();
      }

      return;
    }

    if (serverLabelState.itemId === id) {
      return;
    }

    serverLabelState.itemId = id;
    serverLabelState.name = federatedIds.get(id) || '';
    serverLabelState.nameRequestedFor = null;
    hideServerLabel();
  }

  // The catalog name can be any of the servers holding the title; the live
  // connection report knows which one this session really uses.
  function requestServerLabelName() {
    var id = serverLabelState.itemId;
    if (!id || serverLabelState.nameRequestedFor === id) {
      return;
    }

    serverLabelState.nameRequestedFor = id;
    var epoch = sessionEpoch;
    federationFetch('/Plugins/Federation/Playback/Connection', { credentials: 'same-origin', cache: 'no-store' })
      .then(function (res) { return res.ok ? res.json() : null; })
      .then(function (data) {
        if (epoch !== sessionEpoch || !data || data.federated === false || serverLabelState.itemId !== id) {
          return;
        }

        var reportedItem = normalizeId(data.itemId || '');
        if (reportedItem && reportedItem !== id) {
          return;
        }

        if (typeof data.friend === 'string' && data.friend) {
          serverLabelState.name = data.friend;
          var node = document.getElementById(SERVER_LABEL_ID);
          if (node) {
            node.textContent = 'Playing from ' + data.friend;
          }
        }
      })
      .catch(function () { /* keep the catalog name */ });
  }

  function triggerServerLabel() {
    if (!serverLabelAllowed() || !serverLabelState.itemId) {
      return;
    }

    if (!document.querySelector('video')) {
      hideServerLabel();
      return;
    }

    var now = Date.now();
    if (now - serverLabelState.lastTrigger < SERVER_LABEL_THROTTLE_MS) {
      return;
    }

    serverLabelState.lastTrigger = now;
    var name = serverLabelState.name || federatedIds.get(serverLabelState.itemId) || '';
    if (!name) {
      return;
    }

    injectServerLabelStyle();
    var node = document.getElementById(SERVER_LABEL_ID);
    if (!node) {
      node = document.createElement('div');
      node.id = SERVER_LABEL_ID;
      node.className = 'federation-server-label';
      node.setAttribute('role', 'status');
      document.body.appendChild(node);
    }

    node.textContent = 'Playing from ' + name;
    if (serverLabelState.hideTimer) {
      clearTimeout(serverLabelState.hideTimer);
    }

    serverLabelState.hideTimer = setTimeout(hideServerLabel, SERVER_LABEL_VISIBLE_MS);
  }

  function hookServerLabel() {
    if (document.__federationServerLabelBound) {
      return;
    }

    document.__federationServerLabelBound = true;
    // `playing` and `emptied` do not bubble, so listen in the capture phase.
    document.addEventListener('playing', function (event) {
      if (event.target && event.target.tagName === 'VIDEO') {
        requestServerLabelName();
        triggerServerLabel();
      }
    }, true);
    document.addEventListener('emptied', function (event) {
      if (event.target && event.target.tagName === 'VIDEO') {
        hideServerLabel();
      }
    }, true);
    ['mousemove', 'pointermove', 'touchstart', 'keydown'].forEach(function (name) {
      document.addEventListener(name, triggerServerLabel, true);
    });
  }

  // Federation playback recovery: stock Jellyfin Web originals only.
  // HLS owns retries; the prepared player owns its recovery. Never replace video.src:
  // play() owns the stop, new session, progress, route and viewer notifications.
  var recoveryPlay = null;
  var recoveryAttemptSession = null;
  var recoveryGeneration = 0;
  function recoveryField(obj, key) {
    return obj && (obj[key] !== undefined ? obj[key] : obj[key[0].toLowerCase() + key.slice(1)]);
  }
  function recoveryClear() {
    recoveryGeneration++;
    var play = recoveryPlay; recoveryPlay = null;
    if (!play) return;
    clearTimeout(play.timer); clearTimeout(play.expiry);
    if (play.abort) play.abort.abort();
    if (play.panel) play.panel.remove();
  }
  function recoveryState(play) {
    var manager = play.manager;
    var player = manager.getCurrentPlayer && manager.getCurrentPlayer();
    if (player && typeof manager.getPlayerState === 'function') {
      return recoveryField(manager.getPlayerState(player), 'PlayState');
    }
    return null;
  }
  function recoveryCurrent(play) {
    if (play !== recoveryPlay || play.api !== window.ApiClient || play.user !== currentUserId() || !getToken()) return false;
    try {
      var manager = play.manager;
      var player = manager.getCurrentPlayer && manager.getCurrentPlayer();
      if (player && (player.id === 'federation-adaptive' || player.isLocalPlayer === false)) return false;
      var state = recoveryState(play);
      var session = recoveryField(state, 'PlaySessionId'), source = recoveryField(state, 'MediaSourceId');
      if ((session && session !== play.session) || (source && normalizeId(source) !== play.id)) return false;
      if (play.sdkItem && (player !== play.player || !session || !source
          || (recoveryField(state, 'SecondarySubtitleStreamIndex') ?? -1) >= 0
          || (play.asked && (recoveryField(state, 'AudioStreamIndex') !== play.audio
            || (recoveryField(state, 'SubtitleStreamIndex') ?? -1) !== play.subtitle)))) return false;
      var item = manager.currentItem && manager.currentItem(player);
      return !item || normalizeId(item.Id) === play.id;
    } catch (_) { return false; }
  }
  function recoveryTrack(source, type, index) {
    return (recoveryField(source, 'MediaStreams') || []).find(function (s) {
      return recoveryField(s, 'Type') === type && recoveryField(s, 'Index') === index;
    });
  }
  function recoverySameTrack(from, to, type, oldIndex, newIndex) {
    if (oldIndex === -1 && type === 'Subtitle') return newIndex === -1;
    var a = recoveryTrack(from, type, oldIndex), b = recoveryTrack(to, type, newIndex);
    return !!a && !!b && !!recoveryField(a, 'Language') && ['Language', 'Title', 'IsForced', 'IsHearingImpaired'].every(function (key) {
      return String(recoveryField(a, key) || '').trim().toLowerCase() === String(recoveryField(b, key) || '').trim().toLowerCase();
    });
  }
  function recoveryPlaybackInfo(api, original, args) {
    if (typeof args[0] !== 'string') return original.apply(api, args);
    var id = normalizeId(args[0]);
    var data = args[1];
    var pending = recoveryPlay;
    // Web treats a non-item mediaSourceId supplied directly to play() as an
    // alternate *item*. Supply it to PlaybackInfo instead, exactly once.
    if (pending && pending.launch && id === pending.id
        && (!recoveryField(data, 'MediaSourceId') || normalizeId(recoveryField(data, 'MediaSourceId')) === id)) {
      var valid = recoveryCurrent(pending) && Number(recoveryField(data, 'StartTimeTicks')) === pending.ticks;
      var result = pending.launch;
      recoveryClear();
      // Never turn a rejected replay into an automatic play on an arbitrary copy.
      return valid ? Promise.resolve(result) : Promise.reject(new Error('Playback changed'));
    }
    recoveryClear();
    var generation = recoveryGeneration;
    var info = original.apply(api, args);
    var manager = window.__federationRecoveryManager;
    var user = currentUserId();
    var selector = recoveryField(data, 'MediaSourceId');
    if (window.NativeShell || !manager || !manager.play || !user || !federatedIds.has(id)
        || !recoveryField(data, 'DeviceProfile') || (selector && normalizeId(selector) !== id)) return info;
    Promise.resolve(info).then(function (answer) {
      if (generation !== recoveryGeneration || user !== currentUserId()) return;
      var source = (recoveryField(answer, 'MediaSources') || [])[0];
      var session = recoveryField(answer, 'PlaySessionId');
      if (!session || normalizeId(recoveryField(source, 'Id')) !== id) return;
      recoveryPlay = { api: api, user: user, original: original, data: data, id: id, session: session,
        source: source, manager: manager, ticks: 0, audio: recoveryField(source, 'DefaultAudioStreamIndex'),
        subtitle: recoveryField(source, 'DefaultSubtitleStreamIndex') ?? -1 };
    }).catch(function () {});
    return info;
  }
  // Jellyfin Web 12 uses its SDK, not ApiClient.getPlaybackInfo. Bind only
  // the active local Auto session, not another video or a preloaded version.
  function recoveryFromPlayer(video) {
    var manager = window.__federationRecoveryManager, api = window.ApiClient, user = currentUserId();
    if (window.NativeShell || !api || !user || !manager || !manager.getPlaybackInfo || !manager.currentMediaSource) return;
    var player = manager.getCurrentPlayer();
    if (!player || !player.isLocalPlayer || player.id === 'federation-adaptive') return;
    var item = manager.currentItem(player), source = manager.currentMediaSource(player);
    var id = normalizeId(item && item.Id), state = recoveryField(manager.getPlayerState(player), 'PlayState');
    var session = recoveryField(state, 'PlaySessionId');
    if (!session || session === recoveryAttemptSession || !id || !federatedIds.has(id)
        || item.ServerId !== api.serverId() || item.PresetMediaSource
        || normalizeId(recoveryField(state, 'MediaSourceId')) !== id || normalizeId(recoveryField(source, 'Id')) !== id) return;
    var playlist = recoveryField(state, 'PlayMethod') === 'Transcode';
    if (playlist) {
      // Web labels an MP4 repackaged for HTTP as Transcode. A hard media
      // error can offer a manual restart; HLS owns all buffer/quality retries.
      if (recoveryField(source, 'TranscodingSubProtocol') !== 'hls') return;
      var url = new URL(recoveryField(source, 'TranscodingUrl'), location.origin);
      var path = /\/videos\/([0-9a-f-]+)\/master\.m3u8$/i.exec(url.pathname);
      if (!path || normalizeId(path[1]) !== id
          || url.searchParams.get('TranscodeReasons') !== 'DirectPlayError'
          || url.searchParams.get('PlaySessionId') !== session) return;
    } else if (!['DirectPlay', 'DirectStream'].includes(recoveryField(state, 'PlayMethod'))
        || !/^https?:/i.test(video.currentSrc) || /\.m3u8(?:\?|$)/i.test(video.currentSrc)) return;
    recoveryPlay = { api: api, user: user, id: id, session: session, source: source, manager: manager,
      sdkItem: item, player: player, playlist: playlist, video: video, ticks: 0, audio: recoveryField(state, 'AudioStreamIndex'),
      subtitle: recoveryField(state, 'SubtitleStreamIndex') ?? -1 };
    return recoveryPlay;
  }
  function playbackStamp(seconds) {
    var total = Math.floor(seconds);
    var hours = Math.floor(total / 3600);
    var minutes = Math.floor(total / 60) % 60;
    return (hours ? hours + ':' + String(minutes).padStart(2, '0') : minutes)
      + ':' + String(total % 60).padStart(2, '0');
  }

  // Leave quick skips entirely to Jellyfin. For a slower seek, keep one
  // unobtrusive target visible above the controls, with no polling or fetch.
  var pendingSeek;
  function clearSeek() {
    if (!pendingSeek) return;
    clearTimeout(pendingSeek.timer);
    if (pendingSeek.node) pendingSeek.node.remove();
    pendingSeek = null;
  }
  function seekFeedback(event) {
    var video = event.target;
    if (!video || video.tagName !== 'VIDEO') return;
    if (event.type !== 'seeking') {
      if (pendingSeek && pendingSeek.video === video) clearSeek();
      return;
    }
    if (!loadingOverlayEnabled || window.NativeShell || document.hidden || !video.isConnected
        || !Number.isFinite(video.currentTime) || video.currentTime < 0 || video.closest('.federation-adaptive-surface')) return;
    var manager = window.__federationRecoveryManager;
    var player = manager && manager.getCurrentPlayer();
    var item = player && player.isLocalPlayer && manager.currentItem(player);
    var id = normalizeId(item && item.Id);
    if (!id || !federatedIds.has(id) || item.ServerId !== window.ApiClient.serverId()) return;
    var message = 'Seeking to ' + playbackStamp(video.currentTime);
    if (pendingSeek && pendingSeek.video === video && pendingSeek.id === id && pendingSeek.node) {
      pendingSeek.node.textContent = message;
      return;
    }
    clearSeek();
    var state = pendingSeek = { video: video, id: id, epoch: sessionEpoch };
    state.timer = setTimeout(function () {
      if (pendingSeek !== state) return;
      try {
        if (!video.seeking || !video.isConnected || document.hidden || state.epoch !== sessionEpoch
            || !loadingOverlayEnabled || manager.getCurrentPlayer() !== player
            || normalizeId(manager.currentItem(player).Id) !== id) return clearSeek();
        ensureThemeTokens();
        var node = state.node = document.createElement('div');
        node.id = 'federation-seek';
        node.setAttribute('role', 'status');
        node.style.cssText = 'position:fixed;inset-inline:0;bottom:24%;margin:auto;width:fit-content;max-width:90%;box-sizing:border-box;pointer-events:none;z-index:100003;padding:.45em .85em;border-radius:var(--fed-radius);background:var(--fed-osd-surface);border:1px solid var(--fed-osd-border);color:var(--fed-osd-text);font:500 15px/1.4 var(--fed-font);font-variant-numeric:tabular-nums;';
        node.textContent = message;
        (document.fullscreenElement || document.body).appendChild(node);
        state.timer = setTimeout(clearSeek, 20000);
      } catch (_) { clearSeek(); }
    }, 900);
  }
  ['seeking', 'seeked', 'playing', 'ended', 'emptied', 'error', 'abort'].forEach(function (type) {
    document.addEventListener(type, function (event) { try { seekFeedback(event); } catch (_) { clearSeek(); } }, true);
  });
  document.addEventListener('visibilitychange', clearSeek);
  window.addEventListener('pagehide', clearSeek);

  function recoveryPanel(play, plan) {
    var stamp = playbackStamp(play.ticks / 10000000);
    var panel = document.createElement('div'); panel.id = 'federation-recovery';
    panel.style.cssText = 'position:fixed;inset-inline:1rem;bottom:12%;z-index:100005;margin:auto;width:fit-content;max-width:calc(100% - 2rem);display:flex;align-items:center;justify-content:center;gap:.5rem;flex-wrap:wrap;background:var(--fed-surface-raised);color:var(--fed-text);padding:1rem;border-radius:var(--fed-radius);';
    var status = document.createElement('span'); status.setAttribute('role', 'status');
    status.textContent = 'Playback interrupted.';
    var button = document.createElement('button'); button.className = 'emby-button raised'; button.type = 'button';
    button.textContent = 'Resume at ' + stamp + ' on another copy';
    button.onclick = function () { button.disabled = true; recoveryLaunch(play, plan); };
    var close = document.createElement('button'); close.className = 'emby-button'; close.type = 'button'; close.textContent = 'Dismiss';
    close.onclick = recoveryClear;
    panel.append(status, button, close);
    play.panel = panel; play.status = status;
    var full = document.fullscreenElement;
    (full && full.tagName !== 'VIDEO' ? full : document.body).appendChild(panel);
    play.expiry = setTimeout(function () { if (play === recoveryPlay) recoveryClear(); }, 45000);
  }
  async function recoveryLaunch(play, plan) {
    if (play.busy || !recoveryCurrent(play)) return;
    play.busy = true;
    var id = recoveryField(plan, 'MediaSourceId');
    var audio = recoveryField(plan, 'AudioStreamIndex'), sub = recoveryField(plan, 'SubtitleStreamIndex');
    try {
      var request = Object.assign({}, play.data, { MediaSourceId: id, StartTimeTicks: play.ticks,
        AudioStreamIndex: audio, SubtitleStreamIndex: sub, IsPlayback: true });
      var answer;
      if (play.sdkItem) {
        var info = await play.manager.getPlaybackInfo(play.sdkItem, { mediaSourceId: id, startPositionTicks: play.ticks,
          audioStreamIndex: audio, subtitleStreamIndex: sub });
        answer = { PlaySessionId: info.playSessionId, MediaSources: [info.mediaSource] };
      } else answer = await play.original(play.id, request);
      if (!recoveryCurrent(play)) return;
      var sources = recoveryField(answer, 'MediaSources') || [];
      var next = sources.find(function (s) { return normalizeId(recoveryField(s, 'Id')) === normalizeId(id); });
      var duration = recoveryField(next, 'RunTimeTicks');
      if (!next || !recoveryField(answer, 'PlaySessionId') || recoveryField(answer, 'PlaySessionId') === play.session
          || !(duration > play.ticks) || !(Math.abs(duration - recoveryField(play.source, 'RunTimeTicks')) <= 10000000)
          || !recoverySameTrack(play.source, next, 'Audio', play.audio, audio)
          || !recoverySameTrack(play.source, next, 'Subtitle', play.subtitle, sub)) throw new Error('Copy changed');
      // The click can be much later than the offer, and negotiation can be slow.
      // Redeem only the original offer, never a different server or new tracks.
      var confirmed = await recoveryCheck(play, recoveryField(plan, 'OfferId'));
      if (!recoveryCurrent(play) || !confirmed || recoveryField(confirmed, 'MediaSourceId') !== id
          || (play.slow && (play.video.paused || !play.video.isConnected || document.hidden))) throw new Error('Offer expired');
      if (play.panel) play.panel.remove();
      if (play.sdkItem) {
        // Giving play() a source ID makes Web look up a different *item*.
        // Use its one-play preset path instead, on a copy of the queue item.
        var entry = Object.assign({}, play.sdkItem, { PresetMediaSource: next });
        recoveryClear();
        try {
          await play.manager.play({ items: [entry], serverId: play.api.serverId(), startPositionTicks: play.ticks,
            enableRemotePlayers: false, audioStreamIndex: audio, subtitleStreamIndex: sub });
        } finally { clearVersionPreset(play.manager, entry); }
        return;
      }
      play.launch = Object.assign({}, answer, { MediaSources: [next] });
      clearTimeout(play.expiry);
      play.expiry = setTimeout(function () { if (play === recoveryPlay) recoveryClear(); }, 8000);
      await play.manager.play({ ids: [play.id], serverId: play.api.serverId(), startPositionTicks: play.ticks,
        audioStreamIndex: audio, subtitleStreamIndex: sub });
    } catch (_) {
      if (play === recoveryPlay && play.launch) recoveryClear();
      else if (play === recoveryPlay && play.status) play.status.textContent = 'The other copy is no longer available.';
    }
  }
  async function recoveryOffer(play, slow) {
    if (play.asked || !recoveryCurrent(play) || !play.ticks || !Number.isInteger(play.audio)) return;
    if (slow && (play.video.paused || play.video.readyState >= 3 || !play.video.isConnected || document.hidden)) return;
    play.asked = true;
    recoveryAttemptSession = play.session;
    play.slow = slow;
    try {
      var plan = await recoveryCheck(play);
      if (!plan || !recoveryField(plan, 'OfferId')) return;
      if (!recoveryCurrent(play) || play.abort.signal.aborted || recoveryField(plan, 'StartTimeTicks') !== play.ticks
          || !/^[0-9a-f]{32}$/i.test(recoveryField(plan, 'MediaSourceId'))) return;
      if (slow && recoveryField(plan, 'Automatic')) await recoveryLaunch(play, plan);
      else recoveryPanel(play, plan);
    } catch (_) { /* Let Web handle its normal playback error. */ }
  }
  async function recoveryCheck(play, offerId) {
    play.abort = new AbortController();
    var timeout = setTimeout(function () { play.abort.abort(); }, 8500);
    try {
      var response = await federationFetch('/Plugins/Federation/Playback/Recovery', { method: 'POST', cache: 'no-store',
        signal: play.abort.signal, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({
          ItemId: play.id, PlaySessionId: play.session, PositionTicks: play.ticks, OfferId: offerId,
          AudioStreamIndex: play.audio, SubtitleStreamIndex: play.subtitle, Slow: play.slow, WebPlaylist: !!play.playlist }) });
      return response.ok ? await response.json() : null;
    } finally { clearTimeout(timeout); }
  }
  function recoveryMedia(event) {
    var video = event.target, play = recoveryPlay;
    if (!video || video.tagName !== 'VIDEO' || video.closest('.federation-adaptive-surface')) return;
    if (event.type === 'playing' && play && !recoveryCurrent(play)) { recoveryClear(); play = null; }
    if (!play && (event.type === 'playing' || event.type === 'timeupdate') && !video.paused) play = recoveryFromPlayer(video);
    if (!play || play.launch) return;
    if (event.type === 'playing' && !play.video) {
      if (!recoveryCurrent(play) || !/^https?:/i.test(video.currentSrc) || /\.m3u8(?:\?|$)/i.test(video.currentSrc)
          || (play.manager.playMethod && play.manager.playMethod(play.manager.getCurrentPlayer()) === 'Transcode')) return;
      play.video = video;
    }
    if (play.video !== video) return;
    if (event.type === 'ended' || !recoveryCurrent(play)) { recoveryClear(); return; }
    if (event.type === 'seeking') { clearTimeout(play.timer); play.ticks = 0; if (play.asked) recoveryClear(); return; }
    if (event.type === 'playing' || event.type === 'timeupdate') {
      if (video.seeking || video.error || video.paused || video.readyState < 2) return;
      var ticks = Math.round(video.currentTime * 10000000);
      if (!Number.isSafeInteger(ticks) || ticks <= 0 || (event.type !== 'playing' && ticks === play.ticks)) return;
      clearTimeout(play.timer); play.timer = null;
      if (play.asked) { recoveryClear(); return; }
      play.ticks = ticks; play.failed = false;
      var state = recoveryState(play);
      play.audio = recoveryField(state, 'AudioStreamIndex') ?? play.audio;
      if (state && recoveryField(state, 'SubtitleStreamIndex') !== undefined) play.subtitle = recoveryField(state, 'SubtitleStreamIndex') ?? -1;
      if (!play.sdkItem && typeof play.manager.audioStreamIndex === 'function') play.audio = play.manager.audioStreamIndex() ?? play.audio;
      if (!play.sdkItem && typeof play.manager.subtitleStreamIndex === 'function') play.subtitle = play.manager.subtitleStreamIndex() ?? -1;
    } else if (event.type === 'error') {
      if (video.error && video.error.code === 1) return; // user/DOM abort, not a failed source
      clearTimeout(play.timer);
      play.failed = true;
      play.timer = setTimeout(function () { recoveryOffer(play, false); }, 1200);
    } else if (event.type === 'pause') {
      if (play.asked && play.slow) { recoveryClear(); return; }
      if (!video.error && !play.failed && !play.asked) { clearTimeout(play.timer); play.timer = null; }
    } else if (!play.playlist && !play.timer && !video.paused && !video.seeking) {
      play.timer = setTimeout(function () { play.timer = null; recoveryOffer(play, true); }, 14000);
    }
  }
  ['playing', 'timeupdate', 'waiting', 'stalled', 'pause', 'seeking', 'error', 'ended'].forEach(function (type) {
    document.addEventListener(type, function (event) { try { recoveryMedia(event); } catch (_) { recoveryClear(); } }, true);
  });
  // End Federation playback recovery.

  // Jellyfin can copy the queue row before starting it. Release the
  // one-play preset on both objects, but never clear a newer selection.
  function clearVersionPreset(manager, entry) {
    var picked = entry.PresetMediaSource;
    delete entry.PresetMediaSource;
    try {
      var player = manager.getCurrentPlayer();
      var current = player && player.isLocalPlayer && manager.currentItem(player);
      var preset = current && current.PresetMediaSource;
      if (preset && picked && current.Id === entry.Id && current.ServerId === entry.ServerId
          && preset.Id === picked.Id && (preset === picked
            || (preset.Path && preset.Path === picked.Path && preset.TranscodingUrl === picked.TranscodingUrl)))
        delete current.PresetMediaSource;
    } catch (_) { /* The player closed during startup. */ }
  }

  function hookVersionPlayback() {
    var manager = window.__federationRecoveryManager;
    if (!manager || !manager.play || !manager.getPlaybackInfo || manager.__federationVersionPlay || window.NativeShell) return;
    var play = manager.play, generation = 0;
    manager.__federationVersionPlay = true;
    manager.play = function (options) {
      var turn = ++generation;
      var row = options && options.items && options.items.length === 1 && options.items[0];
      var id = row && normalizeId(row.Id), choice = options && options.mediaSourceId;
      var api = window.ApiClient;
      if (!row || row.PresetMediaSource || !id || !choice || normalizeId(choice) === id || !federatedIds.has(id)
          || !api || row.ServerId !== api.serverId() || !Array.isArray(row.MediaSources)
          || (manager.getCurrentPlayer && manager.getCurrentPlayer() && manager.getCurrentPlayer().isLocalPlayer === false)
          || !row.MediaSources.some(function (s) { return s.Id === choice && !s.Path && s.Type === 'Grouping'; }))
        return play.apply(this, arguments);
      // Web 12 looks up a non-item mediaSourceId as a separate library
      // item. Resolve the chosen file on the original item and give the
      // player a one-use preset, keeping its queue and track preferences.
      var viewer = currentUserId(), epoch = sessionEpoch, self = this;
      // The adaptive player's canPlayItem also handles legacy direct
      // calls. Here the manager must get the exact selector for the preset.
      var lookup = Object.assign({}, options, { federationVersionLookup: true });
      return manager.getPlaybackInfo(row, lookup).then(async function (result) {
        if (turn !== generation) return;
        var source = result && result.mediaSource;
        if (!source || !result.playSessionId || source.Id !== choice || !viewer || viewer !== currentUserId()
            || epoch !== sessionEpoch || api !== window.ApiClient || row.ServerId !== api.serverId())
          throw new Error('Selected version is no longer available.');
        var entry = Object.assign({}, row, { PresetMediaSource: source });
        var next = Object.assign({}, options, { items: [entry] });
        delete next.mediaSourceId;
        try { return await play.call(self, next); }
        finally { clearVersionPreset(manager, entry); }
      });
    };
  }

  function hookPlaybackOverlay() {
    hookVersionPlayback();
    hookServerLabel();
    if (!document.__federationLoadingBound) {
      document.__federationLoadingBound = true;
      // `playing` does not bubble, so listen in the capture phase.
      document.addEventListener('playing', function (event) {
        if (event.target && event.target.tagName === 'VIDEO') {
          stopLoadingOverlay();
        }
      }, true);
      document.addEventListener('error', function (event) {
        if (event.target && event.target.tagName === 'VIDEO') {
          stopLoadingOverlay();
        }
      }, true);
    }

    if (!window.ApiClient || window.ApiClient.__federationLoadingHook) {
      return;
    }

    window.ApiClient.__federationLoadingHook = true;
    if (typeof window.ApiClient.getPlaybackInfo === 'function') {
      var origGetPlaybackInfo = window.ApiClient.getPlaybackInfo.bind(window.ApiClient);
      window.ApiClient.getPlaybackInfo = function (itemId) {
        try { notePlaybackItem(itemId); } catch (e) { /* never get in the way of playback */ }
        try { startLoadingOverlay(itemId); } catch (e) { /* never get in the way of playback */ }
        return recoveryPlaybackInfo(this, origGetPlaybackInfo, arguments);
      };
    }
  }

  // Before anything loads: a library page opened right away otherwise fetched
  // its first page unfiltered, so the selected tab only sometimes applied.
  hookOriginQueries();

  // Everything that depends on who is signed in. The script starts before
  // jellyfin-web has a session on a fresh page load, and stays loaded across
  // sign-out and sign-in: the first catalogue request was refused (no token)
  // and not asked again for 30 seconds, and a person who signed in after the
  // script started was never recognised as an administrator. So this runs at
  // start and again whenever the token appears or changes.
  var sessionToken = '';
  var sessionEpoch = 0;
  var sessionApi = null;
  var sessionInterrupted = false;
  function loadSession() {
    var epoch = ++sessionEpoch;
    sessionApi = window.ApiClient;
    sessionInterrupted = false;
    sessionToken = getToken() || '';
    watchLibraryChanges();
    return Promise.all([refreshFederatedIds(), refreshClientSettings(), resolveAdminState()]).then(function () {
      if (epoch !== sessionEpoch) { return; }
      if (!clientSettingsLoaded || sessionToken !== (getToken() || '')) {
        sessionInterrupted = true;
        return;
      }
      if (currentUserIsAdmin) {
        refreshSharingDisabledIds();
        resumeActiveDownloads();
      }

      scheduleScan();
    });
  }

  function watchSession() {
    var token = getToken() || '';
    // The web client may be installed between the stored-session request
    // and its reply, briefly reporting signed-out before restoring the same
    // token. Bind fresh reads to the live client instead of reviving stale data.
    if (token === sessionToken && (!token || (window.ApiClient === sessionApi && !sessionInterrupted))) {
      watchLibraryChanges();
      return;
    }

    recoveryClear();
    cancelCatalog();
    clearPlaybackConnection();
    connection.item = '';
    serverLabelState.itemId = null;
    serverLabelState.name = '';
    hideServerLabel();
    document.querySelectorAll('.federation-stats').forEach(function (node) { node.remove(); });
    clearTimeout(catalogEventTimer);
    catalogEventTimer = null;
    catalogRefreshDue = false;
    sessionEpoch++;
    if (listRequest) { listRequest.abort(); listRequest = null; }
    nextDownloadCheck = 0;
    activeDownloadsByItem.clear();
    if (sessionToken && token !== sessionToken) { setOriginFilter('all'); }
    sessionToken = '';
    useJellyfinLayout = false;
    showFederatedCloudBadges = false;
    playbackServerLabelEnabled = false;
    clientSettingsLoaded = !token;
    currentUserIsAdmin = false;
    sharingDisabledIds = new Set();
    federatedIds = new Map();
    unavailableIds = new Set();
    catalogNames = [];
    lastCatalogAt = 0;
    hasDirectFriends = false;
    hasFlex = recentImports = false;
    offlineSources = 0;
    clearFriendRows(friendLatest);
    if (editionView) { editionView.links.remove(); editionView = null; }
    catalogLoaded = false;
    catalogTag = '';
    clearFriendRows(friendFavorites);
    clearFriendRows(friendPopular);
    allCardsDirty = true;
    document.querySelectorAll('.federation-source-tag,.federation-badge-corner,.federation-origin-filter,.federation-download-ring').forEach(function (el) { el.remove(); });
    document.querySelectorAll('[data-federation-badge]').forEach(function (el) { el.removeAttribute('data-federation-badge'); });
    if (token) { loadSession(); }
    scheduleScan();
  }

  loadSession();
  window.addEventListener('online', queueCatalogRefresh);
  document.addEventListener('visibilitychange', function () {
    if (document.visibilityState !== 'hidden') {
      watchSession();
      scheduleScan();
      if (catalogRefreshDue || (!catalogRequest && Date.now() - lastCatalogAt > 15000)) { queueCatalogRefresh(); }
    }
  });
  setInterval(function refreshCatalogIfVisible() {
    if (!document.hidden && getToken()) { return refreshFederatedIds(); }
  }, 30 * 1000);
  setInterval(refreshClientSettings, 5 * 60 * 1000);
  setInterval(refreshSharingDisabledIds, 5 * 60 * 1000);

  setInterval(refreshDownloadsList, 3000);

  window.addEventListener('hashchange', scheduleScan);
  window.addEventListener('popstate', scheduleScan);
  setInterval(function scheduleScan() { checkVisiblePage(); }, 1500);
  setInterval(watchSession, 1000);

  var observer = new MutationObserver(onPageMutations);
  observer.observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['data-id', 'class'] });

})();
