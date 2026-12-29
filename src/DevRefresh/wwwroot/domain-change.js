"use strict";

const domainPath = "/api/admin/reduction/domain-changes";

function domainDownload(job) {
  return jobFinished(job)
    ? `<a class="button" href="${domainPath}/${encodeURIComponent(job.id)}/log" download>Скачать журнал</a>` : "";
}

function domainHistory(jobs) {
  if (!jobs.length) return '<div class="empty"><p>Замену домена ещё не запускали.</p></div>';
  return `<div class="table-wrap"><table><thead><tr>
    <th>Запуск</th><th>База и домен</th><th>Состояние</th><th>Этап</th><th>Диагностика</th>
    </tr></thead><tbody>${jobs.map(job => `<tr>
      <td>${formatDate(job.createdAt)}<small>${esc(job.actor)}</small></td>
      <td><strong class="mono">${esc(job.target)}</strong><small>→ ${esc(job.targetDomain)}</small></td>
      <td><span class="badge ${job.status === "Succeeded" ? "" : jobFinished(job) ? "amber" : "gray"}">${esc(jobStateLabel(job))}</span></td>
      <td>${esc(job.stage)}${job.result ? `<small>Записано пользователей ОС — ${number(job.result.changed)}</small>` : ""}
        ${job.error ? `<small class="error-inline">${esc(job.error)}</small>` : ""}</td>
      <td><div class="actions"><button type="button" class="button" data-job-id="${esc(job.id)}">Отчёт</button>${domainDownload(job)}</div></td>
    </tr>`).join("")}</tbody></table></div>`;
}

function domainForm({databases, cluster}) {
  if (!cluster) return '<div class="notice">Укажите кластер и платформу 1С в настройках.</div>';
  if (!databases.length) return '<div class="notice">Нет доступных Dev-баз в состоянии ONLINE.</div>';
  return `<form id="domain-form">
    <div class="analysis-controls">
      <div class="field"><label for="domain-database">Dev-база</label>
        <input type="search" name="database" id="domain-database" placeholder="Начните вводить имя базы" autocomplete="off" list="domain-options" required>
        <datalist id="domain-options">${databases.map(db => `<option value="${esc(db)}"></option>`).join("")}</datalist>
      </div>
      <div class="field"><label for="domain-target">Новый домен</label>
        <input name="targetDomain" id="domain-target" required maxlength="253" value="CORP" spellcheck="false"></div>
      <button type="submit" class="button primary">Заменить домен</button>
    </div>
    <p class="muted">Кластер 1С · ${esc(cluster)}. Закройте сеансы в выбранной базе. В ней должно быть активно расширение для замены домена.</p>
    <div class="form-result" role="status"></div>
  </form>`;
}

async function loadDomainChanges() {
  const content = document.querySelector("#content");
  content.innerHTML = reductionHeader() + `<section class="card">
    <div class="card-header"><div><h2>Замена домена</h2>
      <p>Меняет домен Windows у пользователей с аутентификацией ОС. Логины сохраняются. База не загружается заново.</p></div></div>
    <div class="card-body" id="domain-controls">Загружаем базы…</div></section>
    <section class="card"><div class="card-header"><div><h2>Последние запуски</h2>
      <p>В журнале TXT сохраняются этапы, время и коды ошибок. Имя базы и домен видны в файле.</p></div>
      <button type="button" class="button" id="domain-refresh">Обновить</button></div>
      <div id="domain-history" aria-live="polite">Загружаем историю…</div></section>`;
  const controls = content.querySelector("#domain-controls");
  const history = content.querySelector("#domain-history");
  let timer, revision = 0;
  async function refresh() {
    if (!history.isConnected) return;
    const current = ++revision;
    clearTimeout(timer);
    try {
      const jobs = await api(domainPath);
      if (!history.isConnected || current !== revision) return;
      history.innerHTML = domainHistory(jobs);
      if (jobs.some(job => !jobFinished(job))) timer = setTimeout(refresh, 1800);
    } catch (error) {
      if (current === revision) history.innerHTML = `<div class="notice error">${esc(error.message)}</div>`;
    }
  }
  content.querySelector("#domain-refresh").onclick = refresh;
  void refresh();
  try {
    const catalog = await api(domainPath + "/databases");
    if (!controls.isConnected) return;
    controls.innerHTML = domainForm(catalog);
    const form = controls.querySelector("form");
    if (!form) return;
    form.onsubmit = event => {
      event.preventDefault();
      const name = form.elements.database.value.trim().toLowerCase();
      const database = catalog.databases.find(db => db.toLowerCase() === name);
      if (!database) return result(form, "Выберите Dev-базу из списка.", true);
      const targetDomain = form.elements.targetDomain.value.trim();
      if (!window.confirm(`Заменить домен пользователей ОС на ${targetDomain} в базе ${database}?\n\nСлужба временно очистит список пользователей и вернёт его во время 15-секундного ожидания расширения 1С.`)) return;
      void busy(form, async () => {
        const job = await api(domainPath, {method:"POST", body:JSON.stringify({database, targetDomain, confirmed:true})});
        result(form, `Задание принято · ${job.target} → ${job.targetDomain}`);
        await refresh();
      });
    };
  } catch (error) {
    controls.innerHTML = `<div class="notice error">${esc(error.message)}</div>`;
  }
}
