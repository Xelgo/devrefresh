"use strict";

const overviewDefaults = { query: "", sourceKey: "", ownerKey: "", contour: "dev", minimum: "" };
const overviewFilters = { ...overviewDefaults };
let overviewGroup = "sourceKey";
let overviewSort = { key: "sizeBytes", descending: true };

function overviewSize(bytes) {
  if (bytes == null) return "—";
  const power = bytes === 0 ? 2 : Math.min(4, Math.floor(Math.log2(bytes) / 10));
  const value = (bytes / 1024 ** power).toLocaleString("ru-RU", { maximumFractionDigits: 2 });
  return `${value} ${["Б", "КБ", "МБ", "ГБ", "ТБ"][power]}`;
}

function overviewRows(databases, filters) {
  const query = filters.query.trim().toLowerCase();
  return databases.filter(db =>
    (filters.contour === "all" || db.isTestContour === (filters.contour === "test")) &&
    (!filters.sourceKey || db.sourceKey === filters.sourceKey) &&
    (!filters.ownerKey || db.ownerKey === filters.ownerKey) &&
    (query.startsWith("=") ? db.name.toLowerCase() === query.slice(1) :
      db.name.toLowerCase().includes(query) || db.ownerKey.includes(query)) &&
    (!filters.minimum || (db.sizeBytes != null && db.sizeBytes >= Number(filters.minimum) * 1024 ** 3)));
}

function overviewSummary(rows) {
  let sizeBytes = 0, logBytes = 0, known = 0, logs = 0;
  for (const db of rows) {
    if (db.sizeBytes == null) continue;
    known++;
    sizeBytes += db.sizeBytes;
    if (db.logBytes == null) continue;
    logs++;
    logBytes += db.logBytes;
  }
  return { sizeBytes: known ? sizeBytes : null, logBytes: logs ? logBytes : null, known, logs };
}

function overviewOrder(a, b, { key, descending }) {
  const x = a[key], y = b[key];
  if (x == null || y == null) return (x == null) - (y == null);
  const diff = typeof x === "number" ? x - y : x.localeCompare(y, "ru", { numeric: true });
  return (descending ? -diff : diff) || a.name.localeCompare(b.name, "ru");
}

function overviewGroups(rows, key) {
  const groups = new Map();
  for (const db of rows) {
    const name = db[key];
    if (!groups.has(name)) groups.set(name, []);
    groups.get(name).push(db);
  }
  return Array.from(groups, ([name, items]) => ({ name, count: items.length, ...overviewSummary(items) }));
}

function overviewChart(rows, groupKey) {
  const top = rows.filter(row => row.sizeBytes != null)
    .sort((a, b) => overviewOrder(a, b, { key: "sizeBytes", descending: true })).slice(0, 6);
  if (!top.length) return '<p class="muted">Нет данных о размере файлов.</p>';
  const scale = 100 / (top[0].sizeBytes || 1);
  return top.map(row => {
    const size = row.sizeBytes * scale;
    const split = row.logBytes != null && (!groupKey || row.logs === row.known);
    const log = split ? row.logBytes * scale : 0;
    const label = row.name || "Тестовый контур";
    const action = groupKey ? `data-group="${esc(row.name)}"` : `data-database="${esc(row.name)}"`;
    const title = `${label} · ${overviewSize(row.sizeBytes)} · журнал ${split ? overviewSize(row.logBytes) : "неизвестен"}`;
    return `<button type="button" class="overview-bar" ${action} title="${esc(title)}">
      <span class="mono">${esc(label)}</span>${groupKey ? `<small>Баз · ${number(row.count)}</small>` : ""}
      <strong>${overviewSize(row.sizeBytes)}</strong>
      <svg width="100%" height="9" aria-hidden="true">
        <rect width="${size - log}%" height="9" class="${split ? "overview-data" : "overview-unknown"}"/>
        <rect x="${size - log}%" width="${log}%" height="9" class="overview-log"/>
      </svg></button>`;
  }).join("");
}

function overviewTable(rows) {
  const columns = [["name", "База"], ["sourceKey", "Тип"], ["ownerKey", "Владелец"], ["state", "Состояние"],
    ["sizeBytes", "Всего"], ["logBytes", "Журнал"]];
  return `<div class="table-wrap analysis-table"><table><thead><tr>${columns.map(([key, label]) => {
    const active = overviewSort.key === key;
    const direction = overviewSort.descending ? "descending" : "ascending";
    return `<th aria-sort="${active ? direction : "none"}"><button type="button" data-sort="${key}">${label}${active ? overviewSort.descending ? " ↓" : " ↑" : ""}</button></th>`;
  }).join("")}<th>Таблицы</th></tr></thead><tbody>
    ${[...rows].sort((a,b) => overviewOrder(a, b, overviewSort)).map(db => `<tr>
      <td class="mono"><strong>${esc(db.name)}</strong></td><td class="mono">${esc(db.sourceKey)}</td>
      <td>${db.isTestContour ? "Тестовый контур" : esc(db.ownerKey)}${db.ownerFromName ? "<small>из имени</small>" : ""}</td>
      <td><span class="badge ${db.state === "ONLINE" ? "" : "amber"}">${esc(db.state)}</span></td>
      <td><strong>${overviewSize(db.sizeBytes)}</strong></td><td>${overviewSize(db.logBytes)}</td>
      <td>${db.state === "ONLINE" ? `<button type="button" class="button" data-detail="${esc(db.name)}">К анализу</button>` : "—"}</td>
    </tr>`).join("")}</tbody></table></div>`;
}

function overviewResults(rows, total) {
  if (!rows.length) return `<div class="card empty"><h3>${total ? "По этим условиям баз нет" : "Доступных баз нет"}</h3>
    ${total ? '<button class="button" type="button" data-clear>Сбросить отборы</button>' : ""}</div>`;
  const { sizeBytes, logBytes, known, logs } = overviewSummary(rows);
  const stat = (name, value, note) => `<div class="stat"><div class="stat-label">${name}</div>
    <div class="stat-value">${value}</div><div class="stat-note">${note}</div></div>`;
  const coverage = count => `Учтено баз · ${number(count)} из ${number(rows.length)}`;
  const groups = overviewGroups(rows, overviewGroup);
  return `<div class="stats">
    ${stat("Объём файлов SQL", overviewSize(sizeBytes), coverage(known))}
    ${stat("Баз в отборе", number(rows.length), `Типов · ${number(new Set(rows.map(db => db.sourceKey)).size)}`)}
    ${stat("В том числе журналы", overviewSize(logBytes), logs === known && sizeBytes ? `${number(Math.round(logBytes / sizeBytes * 1000) / 10)} % от объёма файлов` : coverage(logs))}
    </div>
    ${known < rows.length || logs < known ? '<p class="notice">Размеры известны не для всех баз. Итоги и графики учитывают только известные значения. Прочерк означает, что SQL Server не сообщил размер.</p>' : ""}
    <section class="card overview-charts">
      <div class="overview-legend"><span class="overview-data">Данные</span><span class="overview-log">Журнал</span>
      ${logs < known ? '<span class="overview-unknown">Без разбивки</span>' : ""}<small>Нажмите на полосу, чтобы применить отбор</small></div>
      <div class="overview-plots">
        <div><header><h2>Крупнейшие базы</h2><small>Топ-6</small></header>${overviewChart(rows)}</div>
        <div><header><h2>Объём по группам</h2>
          <select aria-label="Группировка объёма" id="overview-group">
            <option value="sourceKey">По типам</option><option value="ownerKey" ${overviewGroup === "ownerKey" ? "selected" : ""}>По владельцам</option>
          </select></header>${overviewChart(groups, overviewGroup)}
          ${groups.length > 6 ? '<small>Показаны 6 крупнейших групп</small>' : ""}
          ${overviewGroup === "ownerKey" && rows.some(db => db.ownerFromName) ? '<small>Для баз без назначенного владельца взята часть имени после названия пула. Она может включать суффикс.</small>' : ""}</div>
      </div>
    </section>
    <section class="card overview-table"><div class="card-header"><div><h2>Список баз · ${number(rows.length)}</h2>
      <p>Показан выделенный размер файлов SQL, включая свободное место внутри них.</p></div></div>
      ${overviewTable(rows)}</section>`;
}

function overviewControls(databases, measuredAt) {
  const options = key => [...new Set(databases.map(db => db[key]).filter(Boolean))].sort()
    .map(value => `<option value="${esc(value)}">${esc(value)}</option>`).join("");
  return `<section class="card overview-controls">
    <div class="overview-toolbar"><h2>Обзор Dev-баз</h2><small>Данные на ${formatDate(measuredAt)}</small>
      <button type="button" class="button" data-reload>Обновить</button></div>
    <div class="overview-filters">
      <div class="field"><label for="overview-query">Поиск</label><input type="search" id="overview-query" name="query" placeholder="База или владелец"></div>
      <div class="field"><label for="overview-contour">Контур</label><select id="overview-contour" name="contour">
        <option value="dev">Разработка</option><option value="test">Тестовый</option><option value="all">Все контуры</option></select></div>
      <div class="field"><label for="overview-type">Тип базы</label><select id="overview-type" name="sourceKey">
        <option value="">Все типы</option>${options("sourceKey")}</select></div>
      <div class="field"><label for="overview-owner">Владелец</label><select id="overview-owner" name="ownerKey">
        <option value="">Все владельцы</option>${options("ownerKey")}</select></div>
      <div class="field"><label for="overview-min">От, ГБ</label><input id="overview-min" type="number" min="0" step="any" placeholder="0" name="minimum"></div>
      <button type="button" class="text-button" data-clear>Сбросить</button>
    </div>
  </section><div id="overview-results"></div>`;
}

async function loadDevOverview() {
  const content = document.querySelector("#content");
  content.innerHTML = reductionHeader() + '<div id="dev-overview"><div class="loading">Получаем размеры файлов SQL…</div></div>';
  const view = content.querySelector("#dev-overview");
  let data;
  try { data = await api(`${devAnalysisPath}/overview`); }
  catch (error) {
    view.innerHTML = `<div class="notice error" role="alert">${esc(error.message)}</div><button type="button" class="button">Повторить</button>`;
    view.querySelector("button").onclick = loadDevOverview;
    return;
  }
  if (!view.isConnected) return;
  view.innerHTML = overviewControls(data.databases, data.measuredAt);
  const controls = view.querySelector(".overview-filters");
  const results = view.querySelector("#overview-results");
  function refresh() {
    if (!controls.querySelector("#overview-min").validity.valid) {
      results.innerHTML = '<p class="notice" role="alert">Введите неотрицательный размер в ГБ.</p>';
      return;
    }
    const rows = overviewRows(data.databases, overviewFilters);
    results.innerHTML = overviewResults(rows, data.databases.length);
  }
  function applyFilters(changes) {
    Object.assign(overviewFilters, changes);
    if (overviewFilters.contour === "test") overviewFilters.ownerKey = "";
    for (const field of controls.querySelectorAll("[name]")) {
      field.value = overviewFilters[field.name];
      if (field.name === "ownerKey") field.disabled = overviewFilters.contour === "test";
      if (field.tagName === "SELECT" && !field.value) overviewFilters[field.name] = "";
    }
    refresh();
  }
  controls.oninput = ({ target }) => {
    if (target.tagName === "SELECT") return;
    overviewFilters[target.name] = target.value;
    refresh();
  };
  view.onchange = ({ target }) => {
    if (target.id === "overview-group") {
      overviewGroup = target.value;
      refresh();
      view.querySelector("#overview-group").focus({ preventScroll: true });
    } else if (target.tagName === "SELECT") applyFilters({ [target.name]: target.value });
  };
  view.onclick = event => {
    const button = event.target.closest("button");
    if (!button) return;
    const action = button.dataset;
    if ("reload" in action) return loadDevOverview();
    if ("clear" in action) applyFilters(overviewDefaults);
    if ("group" in action) applyFilters(action.group ? { [overviewGroup]: action.group } : { contour: "test" });
    if (action.database) applyFilters({ query: "=" + action.database });
    if (action.sort) {
      overviewSort = { key: action.sort, descending: action.sort === overviewSort.key
        ? !overviewSort.descending : ["sizeBytes", "logBytes"].includes(action.sort) };
      const table = results.querySelector(".table-wrap");
      const left = table.scrollLeft;
      refresh();
      results.querySelector(".table-wrap").scrollLeft = left;
      results.querySelector(`[data-sort="${action.sort}"]`).focus({ preventScroll: true });
    }
    if (action.detail) {
      if (devAnalysis.busy) return toast("Дождитесь завершения текущего анализа Dev-базы.");
      devAnalysis.database = action.detail;
      devAnalysis.report = null;
      flow.tab = "dev-analyses";
      loadDevAnalyses();
      window.scrollTo(0, 0);
    }
  };
  applyFilters({});
}
