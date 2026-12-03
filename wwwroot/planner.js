/* Конструктор маршрутів: граф вершин і відрізків, найкоротший час за Нейсмітом.
   Працює і в браузері (глобальний Planner), і в Node.js (require). */
(function (root, factory) {
  if (typeof module === "object" && module.exports) module.exports = factory();
  else root.Planner = factory();
})(typeof self !== "undefined" ? self : this, function () {

  var WEIGHTS = { physical: 0.3, technical: 0.2, navigation: 0.1, objective_hazards: 0.25, remoteness: 0.15 };
  var MAX_PICKS = 8;

  // Час відрізка за правилом Нейсміта: 4 км/год + 1 год на кожні 600 м підйому
  function naismith(km, ascent) { return km / 4 + ascent / 600; }

  function build(nodes, segments) {
    var byId = {}, adj = {};
    nodes.forEach(function (n) { byId[n.id] = n; adj[n.id] = []; });
    segments.forEach(function (s) {
      if (!byId[s.from] || !byId[s.to]) return;
      // туди: підйом і спуск як у файлі; назад: міняємо місцями
      adj[s.from].push({ to: s.to, seg: s, forward: true, km: s.distance_km, asc: s.ascent_m, desc: s.descent_m });
      adj[s.to].push({ to: s.from, seg: s, forward: false, km: s.distance_km, asc: s.descent_m, desc: s.ascent_m });
    });
    Object.keys(adj).forEach(function (k) {
      adj[k].forEach(function (e) { e.time = naismith(e.km, e.asc); });
    });
    // компоненти зв'язності (масиви, між якими є пішохідний зв'язок)
    var comp = {}, c = 0;
    Object.keys(byId).forEach(function (id) {
      if (comp[id] !== undefined) return;
      var stack = [id]; comp[id] = c;
      while (stack.length) {
        var u = stack.pop();
        adj[u].forEach(function (e) { if (comp[e.to] === undefined) { comp[e.to] = c; stack.push(e.to); } });
      }
      c++;
    });
    return { nodes: byId, adj: adj, comp: comp, list: nodes, segments: segments };
  }

  function dijkstra(G, src) {
    var dist = {}, prev = {}, done = {};
    Object.keys(G.nodes).forEach(function (k) { dist[k] = Infinity; });
    dist[src] = 0;
    for (;;) {
      var u = null, best = Infinity;
      for (var k in dist) if (!done[k] && dist[k] < best) { best = dist[k]; u = k; }
      if (u === null) break;
      done[u] = true;
      G.adj[u].forEach(function (e) {
        var nd = dist[u] + e.time;
        if (nd < dist[e.to]) { dist[e.to] = nd; prev[e.to] = { from: u, edge: e }; }
      });
    }
    return { dist: dist, prev: prev };
  }

  function pathSteps(sp, from, to) {
    var steps = [], cur = to;
    while (cur !== from) {
      var p = sp.prev[cur];
      if (!p) return null;
      steps.push({ from: p.from, to: cur, edge: p.edge });
      cur = p.from;
    }
    return steps.reverse();
  }

  function permutations(arr) {
    if (arr.length <= 1) return [arr.slice()];
    var out = [];
    arr.forEach(function (x, i) {
      var rest = arr.slice(0, i).concat(arr.slice(i + 1));
      permutations(rest).forEach(function (p) { out.push([x].concat(p)); });
    });
    return out;
  }

  function levelOf(score) { return score <= 2.0 ? "easy" : score <= 3.0 ? "moderate" : "hard"; }

  function physicalScore(maxDayHours) {
    return maxDayHours <= 3 ? 1 : maxDayHours <= 5 ? 2 : maxDayHours <= 7 ? 3 : maxDayHours <= 9 ? 4 : 5;
  }

  // Основна функція. opts: { selected:[id], start:id|null, roundTrip:bool, dayHours:number, stopFactor:number }
  function plan(G, opts) {
    opts = opts || {};
    var roundTrip = opts.roundTrip !== false;
    var endOpt = opts.end || null;   // власний фініш (інша база); якщо задано, має перевагу над roundTrip
    var dayHours = opts.dayHours || 8;
    var stopFactor = opts.stopFactor || 1.25;
    var result = { plans: [], noData: [], tooMany: [], missing: [], blocked: [] };

    // за замовчуванням обходимо закриті зони: прибираємо вузли й ділянки з високим рівнем обмеження
    if (opts.avoidRestricted) {
      var high = function (r) { return r && r.level === "high"; };
      var okSegs = G.segments.filter(function (s) {
        return !high(s.restriction) && !high(G.nodes[s.from] && G.nodes[s.from].restriction) && !high(G.nodes[s.to] && G.nodes[s.to].restriction);
      });
      (opts.selected || []).forEach(function (id) { if (G.nodes[id] && high(G.nodes[id].restriction)) result.blocked.push(G.nodes[id]); });
      opts = Object.assign({}, opts, { selected: (opts.selected || []).filter(function (id) { return !(G.nodes[id] && high(G.nodes[id].restriction)); }), avoidRestricted: false });
      G = build(G.list, okSegs);
    }

    var picked = (opts.selected || []).filter(function (id) {
      var n = G.nodes[id];
      if (!n) { result.missing.push(id); return false; }
      if (!n.graph) { result.noData.push(n); return false; }
      return true;
    });
    var groups = {};
    picked.forEach(function (id) { (groups[G.comp[id]] = groups[G.comp[id]] || []).push(id); });

    Object.keys(groups).forEach(function (cid) {
      var sel = groups[cid];
      if (sel.length > (opts.fixedOrder ? 12 : MAX_PICKS)) { result.tooMany.push(sel.map(function (i) { return G.nodes[i]; })); return; }

      var inComp = Object.keys(G.nodes).filter(function (k) { return G.comp[k] == cid; });
      var starts;
      if (opts.start && G.comp[opts.start] == cid) starts = [opts.start];
      else {
        starts = inComp.filter(function (k) { var kind = G.nodes[k].kind; return kind === "base" || kind === "village"; });
        if (!starts.length) starts = inComp.slice();
      }

      var spCache = {};
      function sp(id) { return spCache[id] || (spCache[id] = dijkstra(G, id)); }

      // Куди закінчуємо: власний фініш у цій частині графа, або старт (коло), або на останній вершині (null)
      function finishOf(s) { return endOpt && G.comp[endOpt] == cid ? endOpt : (endOpt ? null : (roundTrip ? s : null)); }
      var best = null, perms = opts.fixedOrder ? [sel] : permutations(sel);
      starts.forEach(function (s) {
        perms.forEach(function (order) {
          var total = 0, cur = s, ok = true;
          for (var i = 0; i < order.length && ok; i++) {
            var d = sp(cur).dist[order[i]];
            if (!isFinite(d)) ok = false; else { total += d; cur = order[i]; }
          }
          var fin = finishOf(s);
          if (ok && fin && fin !== cur) {
            var back = sp(cur).dist[fin];
            if (!isFinite(back)) ok = false; else total += back;
          }
          // однакова тривалість: надаємо перевагу меншій кількості кроків
          if (ok && (!best || total < best.total - 1e-9)) best = { total: total, start: s, order: order };
        });
      });
      if (!best) return;

      // повний список кроків
      var seq = [best.start].concat(best.order), steps = [], legs = [];
      var finNode = finishOf(best.start);
      if (finNode && finNode !== seq[seq.length - 1]) seq.push(finNode);
      for (var i = 0; i < seq.length - 1; i++) {
        var ps = pathSteps(sp(seq[i]), seq[i], seq[i + 1]);
        legs.push({ from: seq[i], to: seq[i + 1], steps: ps });
        steps = steps.concat(ps);
      }

      // порядок вершин за першим проходом (транзитом можна пройти вершину раніше)
      var firstSeen = [], seenSel = {};
      [best.start].concat(steps.map(function (st) { return st.to; })).forEach(function (id) {
        if (sel.indexOf(id) >= 0 && !seenSel[id]) { seenSel[id] = 1; firstSeen.push(id); }
      });
      best.order = firstSeen;

      // підсумки
      var km = 0, asc = 0, desc = 0, hours = 0;
      steps.forEach(function (st) {
        st.km = st.edge.km; st.asc = st.edge.asc; st.desc = st.edge.desc; st.time = st.edge.time;
        km += st.km; asc += st.asc; desc += st.desc; hours += st.time;
      });
      legs.forEach(function (lg) {
        lg.km = lg.steps.reduce(function (a, s) { return a + s.km; }, 0);
        lg.asc = lg.steps.reduce(function (a, s) { return a + s.asc; }, 0);
        lg.desc = lg.steps.reduce(function (a, s) { return a + s.desc; }, 0);
        lg.time = lg.steps.reduce(function (a, s) { return a + s.time; }, 0);
      });

      // розбивка за днями: жадібно, по вузлах
      var days = [], day = null;
      steps.forEach(function (st) {
        var t = st.time * stopFactor;
        if (day && day.hours > 0 && day.hours + t > dayHours) { days.push(day); day = null; }
        if (!day) day = { from: st.from, to: st.to, km: 0, asc: 0, desc: 0, hours: 0, naismith: 0, steps: [] };
        day.to = st.to; day.km += st.km; day.asc += st.asc; day.desc += st.desc;
        day.hours += t; day.naismith += st.time; day.steps.push(st);
      });
      if (day) days.push(day);
      days.forEach(function (d) {
        d.overlong = d.hours > dayHours * 1.15;
        d.overnight = G.nodes[d.to].overnight;
      });

      // складність: за найважчим днем і найгіршими оцінками відрізків
      var scores = { technical: 1, navigation: 1, objective_hazards: 1, remoteness: 1 };
      steps.forEach(function (st) {
        Object.keys(scores).forEach(function (k) { if (st.edge.seg[k] > scores[k]) scores[k] = st.edge.seg[k]; });
      });
      var maxDay = days.reduce(function (a, d) { return Math.max(a, d.hours); }, 0);
      scores.physical = physicalScore(maxDay);
      var overall = 0;
      Object.keys(WEIGHTS).forEach(function (k) { overall += scores[k] * WEIGHTS[k]; });
      overall = Math.round(overall * 100) / 100;

      // попередження
      var warnings = [], seen = {};
      function warn(level, text) { if (!seen[text]) { seen[text] = 1; warnings.push({ level: level, text: text }); } }
      var visited = {}; seq.forEach(function (id) { visited[id] = 1; });
      steps.forEach(function (st) { visited[st.from] = 1; visited[st.to] = 1; });
      Object.keys(visited).forEach(function (id) {
        var n = G.nodes[id];
        if (n.restriction) warn(n.restriction.level, n.name + ": " + n.restriction.note);
      });
      steps.forEach(function (st) {
        var r = st.edge.seg.restriction;
        if (r) warn(r.level, "Ділянка " + G.nodes[st.edge.seg.from].name + " — " + G.nodes[st.edge.seg.to].name + ": " + r.note);
      });
      var est = steps.filter(function (st) { return st.edge.seg.quality !== "sourced"; }).length;
      if (est) warn("info", est + " з " + steps.length + " ділянок оцінкові (виведено з даних маршрутів, а не взято з окремого джерела): підйом і час можуть бути занижені.");
      var auto = steps.filter(function (st) { return st.edge.seg.quality === "osm_estimate"; }).length;
      if (auto) warn("warn", auto + " з " + steps.length + " ділянок додано автоматично за мережею стежок OSM: довжина орієнтовна, набір висоти показано лише як різницю висот кінців (реально більший), технічну складність і орієнтування не оцінювали, тому загальна складність може бути занижена. Звірте з GPX і відгуками.");
      days.forEach(function (d, i) {
        if (d.overlong) warn("warn", "День " + (i + 1) + " довший за " + dayHours + " год (" + d.hours.toFixed(1) + " год з зупинками): розбийте ділянку або збільште тривалість дня.");
        if (i < days.length - 1 && !d.overnight) warn("info", "День " + (i + 1) + " закінчується в «" + G.nodes[d.to].name + "», де ночівля не підтверджена: потрібен намет або інше місце.");
      });
      warn("info", "Це чернетка графа: перед виходом звірте маршрут із GPX, збори й обмеження доступу.");

      // профіль висот за вузлами
      var profile = [], dist = 0, e0 = G.nodes[seq[0]].elevation_m;
      if (e0 != null) profile.push({ d: 0, e: e0, name: G.nodes[seq[0]].name });
      steps.forEach(function (st) {
        dist += st.km;
        var e = G.nodes[st.to].elevation_m;
        if (e != null) profile.push({ d: dist, e: e, name: G.nodes[st.to].name });
      });

      result.plans.push({
        massif: G.nodes[best.order[0]].massif,
        start: best.start, order: best.order, roundTrip: roundTrip, end: seq[seq.length - 1],
        legs: legs, steps: steps, days: days, profile: profile, warnings: warnings,
        totals: { km: km, ascent: asc, descent: desc, naismithHours: hours, hoursWithStops: hours * stopFactor, days: days.length },
        difficulty: { scores: scores, overall: overall, level: levelOf(overall) }
      });
    });
    return result;
  }

  // компактний зліпок для збереження на сервері
  function serialize(G, p) {
    return {
      massif: p.massif, start: p.start, order: p.order, roundTrip: p.roundTrip, end: p.end, totals: p.totals, difficulty: p.difficulty,
      days: p.days.map(function (d) { return { from: d.from, to: d.to, km: d.km, asc: d.asc, desc: d.desc, hours: d.hours }; }),
      legs: p.legs.map(function (l) { return { from: l.from, to: l.to, km: l.km, asc: l.asc, desc: l.desc, time: l.time }; }),
      path: [p.start].concat(p.steps.map(function (s) { return s.to; })),
      warnings: p.warnings, profile: p.profile
    };
  }

  function reach(G, src) { return dijkstra(G, src).dist; }

  return { build: build, plan: plan, reach: reach, serialize: serialize, naismith: naismith, WEIGHTS: WEIGHTS, MAX_PICKS: MAX_PICKS };
});
