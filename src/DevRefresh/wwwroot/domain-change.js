"use strict";

const domainPath = "/api/admin/reduction/domain-changes";
const awaitingUsers = job => job.kind === "user-check" && job.status === "Running" && job.result?.returnAt && job.stage === "Пользователи временно убраны";

function userCheckStatus(job) {
  if (awaitingUsers(job)) return `Сохранено пользователей — ${number(job.result.count)}. Автовозврат в ${esc(new Date(job.result.returnAt).toLocaleTimeString("ru-RU"))}.`;
  return job.status === "Succeeded" ? `Возвращено пользователей — ${number(job.result.count)}` : "";
}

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
      <td><strong class="mono">${esc(job.target)}</strong><small>${job.kind === "user-check" ? "Ручная проверка" : "→ " + esc(job.targetDomain)}</small></td>
      <td><span class="badge ${job.status === "Succeeded" ? "" : jobFinished(job) ? "amber" : "gray"}">${esc(jobStateLabel(job))}</span></td>
      <td>${esc(job.stage)}${job.kind === "user-check" ? `<small>${userCheckStatus(job)}</small>` : job.result ? `<small>Записано пользователей ОС — ${number(job.result.changed)}</small>` : ""}
        ${job.error ? `<small class="error-inline">${esc(job.error)}</small>` : ""}</td>
      <td><div class="actions">${awaitingUsers(job) ? `<button type="button" class="button primary" data-return-users="${esc(job.id)}">Вернуть пользователей</button>` : ""}
        <button type="button" class="button" data-job-id="${esc(job.id)}">Отчёт</button>${domainDownload(job)}</div></td>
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
    <p class="muted">Кластер 1С · ${esc(cluster)}. Открытые сеансы сохраняются. Во время замены не редактируйте пользователей 1С.</p>
    <h3>Ручная проверка входа в 1С</h3>
    <p class="muted">Для выбранной базы можно временно убрать пользователей без запуска 1С. Пока список пуст, возможен вход без пароля. Используйте только в изолированной Dev-базе.</p>
    <div class="actions">
      <button type="button" class="button" id="users-pause">Убрать пользователей</button>
      <button type="button" class="button primary" id="users-restore" disabled>Вернуть пользователей</button>
    </div>
    <p class="muted" role="status" id="users-status">Автоматический возврат через 5 минут. Не изменяйте пользователей во время проверки.</p>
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
  let timer, revision = 0, recent = [], sync = () => {};
  async function restore(job) {
    if (!job || !awaitingUsers(job)) return;
    try {
      await api(`${domainPath}/users/${encodeURIComponent(job.id)}/restore`,
        {method:"POST", body:JSON.stringify({database:job.target, confirmed:true})});
      toast(`Запрошен возврат пользователей · ${job.target}`);
    } catch (error) { toast(error.message); }
    await refresh();
  }
  history.onclick = event => {
    const button = event.target.closest("[data-return-users]");
    if (button) {
      button.disabled = true;
      void restore(recent.find(j => j.id === button.dataset.returnUsers));
    }
  };
  async function refresh() {
    if (!history.isConnected) return;
    const current = ++revision;
    clearTimeout(timer);
    try {
      const jobs = await api(domainPath);
      if (!history.isConnected || current !== revision) return;
      recent = jobs;
      sync();
      const html = domainHistory(jobs);
      if (history.innerHTML !== html) history.innerHTML = html;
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
    const selected = () => catalog.databases.find(db => db.toLowerCase() === form.elements.database.value.trim().toLowerCase());
    const pauseButton = controls.querySelector("#users-pause");
    const restoreButton = controls.querySelector("#users-restore");
    const status = controls.querySelector("#users-status");
    const submit = controls.querySelector('[type="submit"]');
    const active = () => recent.find(j => j.target === selected() && !jobFinished(j));
    sync = () => {
      if (form.getAttribute("aria-busy")) return;
      const job = active();
      pauseButton.disabled = submit.disabled = Boolean(job);
      restoreButton.disabled = !job || !awaitingUsers(job);
      status.textContent = job?.kind === "user-check" ? `${job.stage}. ${userCheckStatus(job)}` :
        "Автоматический возврат через 5 минут. Не изменяйте пользователей во время проверки.";
    };
    form.elements.database.oninput = sync;
    sync();
    pauseButton.onclick = () => {
      const database = selected();
      if (!database) return result(form, "Выберите Dev-базу из списка.", true);
      if (!window.confirm(`Убрать пользователей из ${database} на время проверки?\n\nВход в 1С может стать доступен без пароля. При возврате изменения списка за время проверки будут потеряны. Убедитесь, что доступ к базе ограничен. Автовозврат через 5 минут.`)) return;
      void busy(form, async () => {
        const job = await api(domainPath + "/users/pause", {method:"POST", body:JSON.stringify({database, confirmed:true})});
        result(form, `Ручная проверка · ${job.target}. Следите за статусом в последних запусках.`);
        await refresh();
      }).finally(sync);
    };
    restoreButton.onclick = () => {
      restoreButton.disabled = true;
      void restore(active()).finally(sync);
    };
    form.onsubmit = event => {
      event.preventDefault();
      const database = selected();
      if (!database) return result(form, "Выберите Dev-базу из списка.", true);
      const targetDomain = form.elements.targetDomain.value.trim();
      if (!window.confirm(`Заменить домен пользователей ОС на ${targetDomain} в базе ${database}?\n\nСлужба временно очистит список пользователей и вернёт его во время 15-секундного ожидания расширения 1С.`)) return;
      void busy(form, async () => {
        const job = await api(domainPath, {method:"POST", body:JSON.stringify({database, targetDomain, confirmed:true})});
        result(form, `Задание принято · ${job.target} → ${job.targetDomain}`);
        await refresh();
      }).finally(sync);
    };
  } catch (error) {
    controls.innerHTML = `<div class="notice error">${esc(error.message)}</div>`;
  }
}
