// Terminal text highlighting (More > Theme > Terminal highlighting). The rules come from the app
// (RemoteMan.Core.Terminal.TerminalHighlight) as { p: pattern, cs: case-sensitive, sgr: "1;91" }, in priority order.
//
// Output is scanned as it arrives: escape sequences pass through untouched (and are read to follow the colour
// state), plain text gets SGR colour codes around each match. Only text in the terminal's default colour is
// coloured, so ls, git and coloured prompts keep their own colours, and nothing is touched on the alternate
// screen (vim, htop, less, nano). Colours are ANSI palette colours, so they follow the terminal theme.
(function (root) {
  'use strict';

  function createHighlighter(rules) {
    rules = (rules || []).filter(r => r && r.p);
    const groups = [];
    for (const cs of [false, true]) {
      const list = rules.map((r, i) => ({ r, i })).filter(x => !!x.r.cs === cs);
      if (!list.length) continue;
      try {
        groups.push({ re: new RegExp(list.map(x => '(' + x.r.p + ')').join('|'), cs ? 'g' : 'gi'), list });
      } catch (e) {
        // A pattern this browser can't compile: try them one by one and drop the bad ones.
        const ok = list.filter(x => { try { new RegExp(x.r.p); return true; } catch (e2) { return false; } });
        if (ok.length) groups.push({ re: new RegExp(ok.map(x => '(' + x.r.p + ')').join('|'), cs ? 'g' : 'gi'), list: ok });
      }
    }
    const active = groups.length > 0;

    // What the stream has set so far.
    let alt = false, fgDefault = true, bold = false, dim = false, ul = false, inverse = false;
    let carry = '';

    function resetSgr() { fgDefault = true; bold = dim = ul = inverse = false; }

    function sgr(params) {
      const p = params === '' ? ['0'] : params.split(/[;:]/);
      for (let k = 0; k < p.length; k++) {
        const n = p[k] === '' ? 0 : +p[k];
        if (n === 0) resetSgr();
        else if (n === 1) bold = true;
        else if (n === 2) dim = true;
        else if (n === 22) bold = dim = false;
        else if (n === 4) ul = true;
        else if (n === 24) ul = false;
        else if (n === 7) inverse = true;
        else if (n === 27) inverse = false;
        else if ((n >= 30 && n <= 37) || (n >= 90 && n <= 97)) fgDefault = false;
        else if (n === 39) fgDefault = true;
        else if (n === 38) { fgDefault = false; k += +p[k + 1] === 5 ? 2 : 4; }
        else if (n === 48) k += +p[k + 1] === 5 ? 2 : 4;
      }
    }

    function csi(body, final) {
      if (final === 'm') { if (/^[\d;:]*$/.test(body)) sgr(body); return; }
      if ((final === 'h' || final === 'l') && body[0] === '?') {
        for (const v of body.slice(1).split(';')) if (v === '1049' || v === '1047' || v === '47') alt = final === 'h';
      }
    }

    // Length of the escape sequence at s[i] (s[i] is ESC), or -1 when it isn't complete yet.
    function escapeLength(s, i) {
      if (i + 1 >= s.length) return -1;
      const c = s[i + 1];
      if (c === '[') {
        let j = i + 2;
        while (j < s.length) {
          const code = s.charCodeAt(j);
          if (code >= 0x40 && code <= 0x7e) { csi(s.slice(i + 2, j), s[j]); return j + 1 - i; }
          if (code < 0x20 || code > 0x7e) return j - i;   // broken: stop here
          j++;
        }
        return -1;
      }
      if (c === ']' || c === 'P' || c === '_' || c === '^' || c === 'X') {
        for (let j = i + 2; j < s.length; j++) {
          if (s[j] === '\x07' && c === ']') return j + 1 - i;
          if (s[j] === '\x1b') return j + 1 < s.length ? (s[j + 1] === '\\' ? j + 2 - i : j - i) : -1;
        }
        return -1;
      }
      if (c === '(' || c === ')' || c === '*' || c === '+' || c === '#' || c === '%') return i + 2 < s.length ? 3 : -1;
      if (c === 'c') { resetSgr(); alt = false; }
      return 2;
    }

    function colour(text) {
      if (alt || !fgDefault || inverse || !text) return text;
      let out = '', pos = 0;
      while (pos < text.length) {
        let best = null, bestRule = -1;
        for (const g of groups) {
          g.re.lastIndex = pos;
          let m;
          while ((m = g.re.exec(text)) && m[0].length === 0) g.re.lastIndex = m.index + 1;
          if (!m) continue;
          let gi = 1; while (gi < m.length && m[gi] === undefined) gi++;
          const ri = g.list[Math.min(gi, g.list.length) - 1].i;
          if (!best || m.index < best.index || (m.index === best.index && ri < bestRule)) { best = m; bestRule = ri; }
        }
        if (!best) break;
        const r = rules[bestRule];
        let on = r.sgr.split(';'), off = ['39'];
        if (on.includes('1')) { if (bold || dim) on = on.filter(x => x !== '1'); else off.push('22'); }
        if (on.includes('4')) { if (ul) on = on.filter(x => x !== '4'); else off.push('24'); }
        // Nothing left to add (bold or underline already on): leave the match as it is. An empty SGR would reset.
        out += on.length ? text.slice(pos, best.index) + '\x1b[' + on.join(';') + 'm' + best[0] + '\x1b[' + off.join(';') + 'm'
                         : text.slice(pos, best.index + best[0].length);
        pos = best.index + best[0].length;
      }
      return out + text.slice(pos);
    }

    // Big chunks can end mid-word ("err" now, "or" in the next one): keep the last word back until more
    // output comes or flush() runs. Small chunks (typing, prompts) are never held.
    function holdBack(text, chunkLength) {
      if (chunkLength < 256 || !text || /\s$/.test(text)) return 0;
      const m = /\S{1,200}$/.exec(text);
      return m && m.index > 0 ? m[0].length : 0;
    }

    function process(data, final) {
      if (!active) { const s = carry + data; carry = ''; return s; }
      const s = carry + data;
      carry = '';
      let out = '', i = 0;
      while (i < s.length) {
        const esc = s.indexOf('\x1b', i);
        const end = esc < 0 ? s.length : esc;
        let text = s.slice(i, end);
        if (esc < 0 && !final) {
          const keep = holdBack(text, data.length);
          if (keep) { carry = text.slice(text.length - keep); text = text.slice(0, text.length - keep); }
        }
        out += colour(text);
        if (esc < 0) break;
        const n = escapeLength(s, esc);
        if (n < 0) {
          if (final) { out += s.slice(esc); } else carry = s.slice(esc);
          break;
        }
        out += s.substr(esc, n);
        i = esc + n;
      }
      return out;
    }

    return {
      active,
      /** Output to write now; some may be kept back (see pending). */
      write: data => process(data, false),
      /** Whatever was kept back, highlighted. */
      flush: () => carry ? process('', true) : '',
      get pending() { return carry.length > 0; },
    };
  }

  root.createHighlighter = createHighlighter;
  if (typeof module !== 'undefined') module.exports = { createHighlighter };
})(typeof window !== 'undefined' ? window : globalThis);
