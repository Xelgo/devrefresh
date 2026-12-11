const devCreateModes = { empty: "Пустая база", shrink: "Shrink", full: "Full", developer_copy: "Другая Dev-база", dt: "Выгрузка .dt" };
const devCreateApi = "/api/refresh/create";

function rasSettingsMarkup(value) {
  const cluster = value.cluster && value.cluster !== "00000000-0000-0000-0000-000000000000" ? value.cluster : "";
  return '<section class="card" id="ras-settings"><div class="card-header"><h2>Сервер администрирования 1С (RAS)</h2></div>'
    + '<div class="card-body"><form id="ras-form"><div class="form-grid">'
    + '<div class="field"><label for="ras-host">Адрес сервера RAS</label><input id="ras-host" name="host" required value="' + esc(value.host) + '"></div>'
    + '<div class="field"><label for="ras-port">Порт</label><input id="ras-port" name="port" type="number" min="1" max="65535" required value="' + esc(value.port) + '"></div>'
    + '<div class="field"><label for="ras-user">Логин администратора кластера</label><input id="ras-user" name="username" autocomplete="off" value="' + esc(value.username) + '"></div>'
    + '<div class="field"><label for="ras-password">Пароль администратора кластера</label><input id="ras-password" name="password" type="password" autocomplete="new-password" '
    + (value.passwordConfigured ? 'placeholder="Пароль сохранён"' : '') + '>'
    + '<small>Оставьте поля пустыми, если в кластере нет администратора.</small>'
    + '<label data-ras-clear-password' + (value.passwordConfigured ? '' : ' hidden') + '><input name="clearPassword" type="checkbox"> Удалить сохранённый пароль</label></div>'
    + '<div class="field"><label for="ras-cluster">Кластер 1С</label><select id="ras-cluster" name="cluster" required><option value="">Проверьте подключение</option>'
    + (cluster ? '<option selected value="' + esc(cluster) + '">' + esc(cluster) + '</option>' : '') + '</select></div>'
    + '<div class="field"><label for="ras-pool">Пул баз</label><input id="ras-pool" name="pool" maxlength="33" value="' + esc(value.pool) + '" required></div>'
    + '<div class="field full"><label for="ras-bin">Папка bin платформы 1С</label><input id="ras-bin" name="platformDirectory" value="' + esc(value.platformDirectory) + '"><small>Можно оставить пустой, если папка платформы уже настроена.</small></div>'
    + '</div><div class="form-actions"><button class="button" type="button" data-test-ras>Проверить подключение</button><button class="button primary" type="submit">Сохранить</button></div>'
    + '<div class="form-result" role="status"></div></form></div></section>'
    + '<section class="card"><div class="card-header"><h2>Владельцы существующих Dev-баз</h2></div><div class="card-body">'
    + '<form id="dev-owner-form"><div class="form-grid"><div class="field"><label for="dev-owner-db">Имя базы</label><input id="dev-owner-db" name="database" required></div>'
    + '<div class="field"><label for="dev-owner-login">Доменная учётная запись</label><input id="dev-owner-login" name="owner" required placeholder="DOMAIN\\user"></div></div>'
    + '<div class="form-actions"><button class="button" type="submit">Сопоставить владельца</button></div><div class="form-result" role="status"></div></form></div></section>';
}

function rasInput(form) {
  const { clearPassword, ...input } = Object.fromEntries(new FormData(form));
  return { ...input, port: Number(input.port), cluster: input.cluster || null,
    password: clearPassword ? "" : input.password || null };
}

async function openDevCreate() {
  const dialog = document.querySelector("#dev-create-dialog");
  if (dialog.open) return;
  dialog.setAttribute("aria-labelledby","dev-create-title");
  dialog.innerHTML = '<h2 id="dev-create-title">Создать новую дев базу</h2><p>Получаем типы баз…</p>';
  dialog.showModal();
  try {
    const catalog = await api(devCreateApi + "/types");
    if (!dialog.open) return;
    const user = state.session.user;
    dialog.innerHTML = '<form id="dev-create-form"><h2 id="dev-create-title">Создать новую дев базу</h2><div class="form-grid">'
      + '<div class="field"><label for="dev-create-type">Тип базы</label><select id="dev-create-type" name="databaseType" required><option value="">Выберите тип</option>'
      + catalog.types.map(type => '<option value="' + esc(type) + '">' + esc(type) + '</option>').join("") + '</select></div>'
      + '<div class="field"><label for="dev-create-login">Корпоративный логин</label><input id="dev-create-login" readonly value="' + esc(user.ownerKey ?? "") + '"></div>'
      + (user.isAdmin ? '<div class="field full"><label for="dev-create-owner">Создать для сотрудника</label><input id="dev-create-owner" name="owner" placeholder="DOMAIN\\user" '
        + (user.kind === "local" ? 'required' : '') + '></div>' : '')
      + '<div class="field"><label for="dev-create-suffix">Суффикс</label><input id="dev-create-suffix" name="suffix" maxlength="128" placeholder="Например, upd"></div>'
      + '<div class="field"><label for="dev-create-name">Итоговое имя</label><input id="dev-create-name" name="preview" readonly></div></div>'
      + '<div data-create-options></div><div class="form-result" role="status"></div>'
      + '<div class="dialog-actions"><button class="button" type="button" data-close-dev-create>Отмена</button><button class="button primary" type="submit" disabled>Проверить план</button></div></form>';
    const form = dialog.querySelector("form");
    let generation = 0;
    let options;
    const preview = () => {
      const suffix = form.elements.suffix.value.trim().toLowerCase();
      const login = options?.login ?? user.ownerKey;
      form.elements.preview.value = form.elements.databaseType.value && login
        ? [form.elements.databaseType.value, options?.pool ?? catalog.pool, login, suffix].filter(Boolean).join("_") : "";
    };
    form.elements.suffix.addEventListener("input", preview);
    const loadOptions = async () => {
      const current = ++generation;
      const panel = form.querySelector("[data-create-options]");
      form.querySelector('[type="submit"]').disabled = true;
      options = null;
      preview();
      const type = form.elements.databaseType.value;
      const owner = form.elements.owner?.value.trim();
      if (!type || (user.kind === "local" && !owner)) { panel.textContent = ""; return; }
      panel.textContent = "Проверяем квоту и источники…";
      try {
        const query = new URLSearchParams({ type });
        if (owner) query.set("owner", owner);
        const data = await api(devCreateApi + "/options?" + query);
        if (current !== generation || !form.isConnected) return;
        options = data;
        form.querySelector("#dev-create-login").value = data.login;
        preview();
        const { quota } = data;
        panel.innerHTML = '<p>Использовано баз этого типа: <strong>' + quota.used + ' из ' + quota.limit + '</strong></p>'
          + (quota.databases.length ? '<ul>' + quota.databases.map(name => '<li class="mono">' + esc(name) + '</li>').join("") + '</ul>' : '')
          + (quota.ambiguous.length ? '<p class="error-inline">Администратору нужно сопоставить владельца: ' + esc(quota.ambiguous.join(", ")) + '</p>' : '')
          + (quota.used >= quota.limit ? '<p class="error-inline">Достигнут лимит баз этого типа.</p>' : '')
          + '<div class="field"><label for="dev-create-mode">Начальное содержимое</label><select id="dev-create-mode" name="mode" required><option value="">Выберите вариант</option>'
          + data.modes.map(mode => '<option value="' + esc(mode.mode) + '"' + (mode.available ? '' : ' disabled') + '>'
            + esc(devCreateModes[mode.mode] + (mode.available ? '' : ' — ' + mode.reason)) + '</option>').join("") + '</select></div>'
          + '<div data-create-source></div>';
        const mode = form.elements.mode;
        mode.addEventListener("change", () => {
          const source = panel.querySelector("[data-create-source]");
          const selected = data.modes.find(item => item.mode === mode.value);
          if (mode.value === "developer_copy") {
            source.innerHTML = '<div class="field"><label for="dev-create-source">База-источник</label><select id="dev-create-source" name="sourceDatabase" required><option value="">Выберите базу</option>'
              + data.sources.map(item => '<option value="' + esc(item.name) + '">' + esc(item.name + (item.sizeBytes ? ' · ' + formatSize(item.sizeBytes) : '')) + '</option>').join("")
              + '</select></div>';
          } else {
            source.innerHTML = selected?.backup ? '<p class="muted">' + esc(creationArchiveLabel(selected.backup)) + '</p>' : '';
          }
          form.querySelector('[type="submit"]').disabled = !mode.value || quota.used >= quota.limit || quota.ambiguous.length > 0;
        });
      } catch (error) {
        if (current === generation && form.isConnected) panel.textContent = error.message;
      }
    };
    form.elements.databaseType.addEventListener("change", loadOptions);
    form.elements.owner?.addEventListener("change", loadOptions);
  } catch (error) {
    if (!dialog.open) return;
    dialog.innerHTML = '<h2 id="dev-create-title">Создать новую дев базу</h2><p class="error-inline">' + esc(error.message) + '</p>'
      + '<div class="dialog-actions">' + (state.session.user.isAdmin ? '<button class="button" data-open-ras>Настройки RAS</button>' : '')
      + '<button class="button" data-close-dev-create>Закрыть</button></div>';
  }
}

function creationArchiveLabel(backup) {
  return [backup.name, backup.backupDate ? "Данные на " + backup.backupDate : "", formatSize(backup.size)].filter(Boolean).join(" · ");
}

function showDevCreationPlan(form, plan) {
  const dialog = form.closest("dialog");
  form.hidden = true;
  const confirm = document.createElement("form");
  confirm.id = "dev-create-confirm";
  confirm.dataset.plan = plan.planId;
  confirm.dataset.request = crypto.randomUUID();
  const operations = plan.operations.map(item => 'Подмена домена на ' + item.targetDomain).join(", ");
  confirm.innerHTML = '<h2 id="dev-create-confirm-title">Подтвердите создание</h2><p class="mono">' + esc(plan.database) + '</p><dl>'
    + '<dt>Владелец</dt><dd>' + esc(plan.owner) + '</dd><dt>Тип и пул</dt><dd>' + esc(plan.type + " / " + plan.pool) + '</dd>'
    + '<dt>Серверы</dt><dd>' + esc(plan.sqlServer + " / " + plan.cluster) + '</dd>'
    + '<dt>Начальное содержимое</dt><dd>' + esc(devCreateModes[plan.mode]) + '</dd>'
    + (plan.source || plan.sourceDatabase ? '<dt>Источник</dt><dd>' + esc(plan.source ? creationArchiveLabel(plan.source) : plan.sourceDatabase) + '</dd>' : '')
    + (operations ? '<dt>После восстановления</dt><dd>' + esc(operations) + '</dd>' : '')
    + '<dt>Использовано мест</dt><dd>' + plan.quota.used + ' из ' + plan.quota.limit + '</dd></dl>'
    + '<div class="form-result" role="status"></div><div class="dialog-actions"><button class="button" type="button" data-back-dev-create>Назад</button>'
    + '<button class="button primary" type="submit">' + (plan.mode === "empty" ? "Создать базу" : "Создать и восстановить") + '</button></div>';
  dialog.append(confirm);
  dialog.setAttribute("aria-labelledby","dev-create-confirm-title");
  confirm.querySelector("[data-back-dev-create]").focus();
}

function creationJobMarkup(job) {
  const value = job.result;
  if (value?.connectionString) return '<div class="detail-row"><span>Подключение 1С</span><code>' + esc(value.connectionString) + '</code></div>';
  if (!value?.cleanup) return "";
  const labels = { removed: "Удалено", absent: "Отсутствует", not_created: "Не создавалось", error: "Ошибка", unverified: "Не удалось проверить" };
  return Object.entries({ cluster: "Удаление из кластера", sql: "Удаление SQL-базы" }).map(([key, title]) => {
    const item = value.cleanup[key];
    if (!item) return "";
    return '<div class="detail-row"><span>' + title + '</span><strong>' + esc(labels[item.status] ?? item.status)
      + '</strong>' + (item.error ? '<small class="error-inline">' + esc(item.error) + '</small>' : '')
      + (item.attempts?.length ? '<ul>' + item.attempts.map(text => '<li>' + esc(text) + '</li>').join("") + '</ul>' : '') + '</div>';
  }).join("");
}

document.addEventListener("click", async event => {
  const button = event.target.closest("button");
  if (!button) return;
  if (button.hasAttribute("data-dev-create")) await openDevCreate();
  if (button.hasAttribute("data-close-dev-create")) document.querySelector("#dev-create-dialog").close();
  if (button.hasAttribute("data-back-dev-create")) {
    const confirmation = document.querySelector("#dev-create-confirm");
    confirmation.closest("dialog").setAttribute("aria-labelledby","dev-create-title");
    confirmation.remove();
    document.querySelector("#dev-create-form").hidden = false;
  }
  if (button.hasAttribute("data-open-ras")) {
    document.querySelector("#dev-create-dialog").close();
    await navigate("settings");
    document.querySelector("#ras-settings")?.scrollIntoView();
  }
  if (button.hasAttribute("data-test-ras")) {
    const form = button.form;
    button.disabled = true;
    try {
      const value = await api("/api/admin/dev-ras/test", {method:"POST",body:JSON.stringify(rasInput(form))});
      form.elements.cluster.replaceChildren(new Option("Выберите кластер", ""), ...value.clusters.map(cluster =>
        new Option(cluster.name + " · " + cluster.address, cluster.id, false, cluster.id === value.selected)));
      result(form, value.authenticated ? "Подключение и доступ к кластеру проверены." : "Выберите кластер и повторите проверку.");
    } catch(error) { result(form,error.message,true); }
    finally { button.disabled=false; }
  }
});

document.addEventListener("change", event => {
  const field = event.target;
  if (field.form?.id === "ras-form" && ["host","port"].includes(field.name)) {
    field.form.elements.cluster.replaceChildren(new Option("Проверьте подключение", ""));
  }
  if (field.form?.id === "ras-form" && field.name === "clearPassword") {
    field.form.elements.password.disabled = field.checked;
  }
});

document.addEventListener("submit", event => {
  const form = event.target;
  if (form.id === "ras-form") return busy(form, async () => {
    const saved = await api("/api/admin/dev-ras", {method:"PUT",body:JSON.stringify(rasInput(form))});
    state.settings.devRas = saved;
    form.elements.password.value = "";
    form.elements.password.disabled = false;
    form.elements.password.placeholder = saved.passwordConfigured ? "Пароль сохранён" : "";
    form.elements.clearPassword.checked = false;
    form.querySelector("[data-ras-clear-password]").hidden = !saved.passwordConfigured;
    result(form,"Настройки RAS сохранены.");
  });
  if (form.id === "dev-owner-form") return busy(form, async () => {
    await api("/api/admin/dev-ras/owner", {method:"PUT",body:JSON.stringify(Object.fromEntries(new FormData(form)))});
    result(form,"Владелец сохранён.");
  });
  if (form.id === "dev-create-form") return busy(form, async () => {
    const input = Object.fromEntries(new FormData(form));
    delete input.preview;
    const plan = await api(devCreateApi + "/prepare", {method:"POST",body:JSON.stringify(input)});
    if (plan.status !== "ready") throw new Error("Уточните тип базы и источник.");
    if (form.closest("dialog")?.open) showDevCreationPlan(form,plan);
  });
  if (form.id === "dev-create-confirm") return busy(form, async () => {
    const job = await api(devCreateApi + "/start", {method:"POST",body:JSON.stringify({
      planId:form.dataset.plan,requestId:form.dataset.request,confirmCreate:true
    })});
    form.closest("dialog").close();
    toast("Создание базы поставлено в очередь.");
    await navigate("jobs");
    await openJob(job.id);
  });
});
