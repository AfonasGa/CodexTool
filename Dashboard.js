"use strict";

const form = document.querySelector("#settings");
const connection = document.querySelector("#connection");
const save = document.querySelector("#save");
const exit = document.querySelector("#exit");
const update = document.querySelector("#update");
const telegramTest = document.querySelector("#telegram-test");
const installHooks = document.querySelector("#install-hooks");
const feedback = document.querySelector("#feedback");
const preview = document.querySelector(".activity");
const badge = document.querySelector("#badge");
const options = ["Project", "File", "Model", "Agents", "Limits", "Timer", "Badge", "AutoUpdate", "KeepAwake", "KeepDisplayOn", "SleepAfterTask", "TelegramResume", "TrayNotifications"];
const example = { project: "CodexRPC", work: "Изменяет file.c", model: "gpt-6.2 / high", agents: 2, limits: "5ч 89% · 7д 95%" };
const fields = form.elements;
let state;
let dirty = false;
let writing = false;
let exited = false;
let revision = 0;
let installingHooks = false;
let historySignature = "";
let key = location.hash.slice(1);
if (key) {
  sessionStorage.setItem("codex-panel", key);
  history.replaceState(null, "", location.pathname);
} else {
  key = sessionStorage.getItem("codex-panel");
}

function readForm() {
  return {
    Startup: fields.startup.checked,
    Paused: fields.paused.checked,
    Telegram: {
      Enabled: fields.telegramenabled.checked,
      UserId: fields.telegramid.value,
      Token: fields.telegramtoken.value,
      Remove: fields.telegramremove.checked
    },
    Options: {
      ...Object.fromEntries(options.map(name => [name, fields[name.toLowerCase()].checked])),
      Idle: !fields.hideIdle.checked,
      Rotation: Number(fields.rotation.value)
    }
  };
}

function writeForm(data) {
  for (const name of options) fields[name.toLowerCase()].checked = data.options[name];
  fields.hideIdle.checked = !data.options.Idle;
  fields.rotation.value = data.options.Rotation;
  fields.startup.checked = data.startup;
  fields.paused.checked = data.paused;
  fields.telegramenabled.checked = data.telegram.Enabled;
  fields.telegramid.value = data.telegram.UserId;
  fields.telegramtoken.placeholder = data.telegram.Configured ? "Токен сохранён" : "";
  fields.telegramremove.checked = false;
  document.querySelector("#forget-token").hidden = !data.telegram.Configured;
}

function elapsed(started) {
  if (!started) return "0:42";
  const seconds = Math.max(0, Math.floor(Date.now() / 1000 - started));
  const minutes = Math.floor(seconds / 60);
  return minutes + ":" + String(seconds % 60).padStart(2, "0");
}

function render() {
  if (!state) return;
  const { Options: config, Paused: paused } = readForm();
  const live = state.live;
  const data = live ?? example;
  const showCard = !paused && Boolean(live || config.Idle);
  const details = config.File ? data.work : "Работает над задачей";
  const position = live && state.projects.length > 1 ? ` [${state.current + 1}/${state.projects.length}]` : "";
  const model = config.Model ? "Модель: " + (data.model || "нет данных") : "";
  const agents = config.Agents ? "Субагенты: " + data.agents : "";
  const badgeText = [model, agents].filter(Boolean).join(" · ");
  const limits = config.Limits && data.limits ? "Осталось: " + data.limits : "";
  badge.hidden = !(config.Badge && badgeText);
  document.querySelector("#preview-kind").textContent = live ? "Текущая задача" : "Пример";
  document.querySelector("#details").textContent = config.Project
    ? `${data.project}${position} · ${details}` : details;
  document.querySelector("#metadata").textContent = [config.Badge ? "" : badgeText, limits].filter(Boolean).join(" · ");
  document.querySelector("#badge-info").textContent = badgeText;
  document.querySelector("#clock").textContent = config.Timer ? elapsed(data.started) : "";
  preview.hidden = !showCard;
  document.querySelector("#empty").hidden = showCard;

  const projects = state.projects.map((name, index) => {
    const row = document.createElement("li");
    row.className = index === state.current ? "active" : "project";
    row.textContent = name;
    return row;
  });
  if (!projects.length) {
    const row = document.createElement("li");
    row.textContent = "Нет активных проектов";
    projects.push(row);
  }
  document.querySelector("#projects").replaceChildren(...projects);
  const recentStates = JSON.stringify(state.tray);
  if (recentStates !== historySignature) {
    historySignature = recentStates;
    document.querySelector("#tray-history").replaceChildren(...state.tray.map(entry => {
      const row = document.createElement("li");
      const icon = document.createElement("img");
      icon.src = "/tray/" + entry.Face + ".ico";
      icon.alt = "";
      icon.width = icon.height = 24;
      const label = document.createElement("span");
      label.textContent = entry.Label;
      const time = document.createElement("time");
      const at = new Date(entry.Time * 1000);
      time.dateTime = at.toISOString();
      time.textContent = at.toLocaleTimeString("ru-RU", { hour: "2-digit", minute: "2-digit" });
      row.append(icon, label, time);
      return row;
    }));
  }
}

async function api(path, body) {
  const headers = { "X-Codex-Panel": key ?? "" };
  const request = { headers, cache: "no-store" };
  if (body) {
    headers["Content-Type"] = "application/json";
    request.method = "POST";
    request.body = JSON.stringify(body);
  }
  const response = await fetch(path, request);
  if (!response.ok) throw new Error(String(response.status));
  const data = await response.json();
  if (data.error) throw new Error(data.error);
  return data;
}

function online(data) {
  state = data;
  if (!dirty) writeForm(state);
  connection.textContent = state.status;
  connection.dataset.online = "true";
  installHooks.disabled = installingHooks;
  document.querySelector("#startup-status").textContent = data.startupStatus;
  save.disabled = !dirty || writing;
  exit.disabled = writing;
  update.disabled = writing || data.checkingUpdates;
  telegramTest.disabled = writing || dirty || !data.telegram.Configured || data.telegram.sending;
  document.querySelector("#telegram-status").textContent = data.telegram.status;
  document.querySelector("#sleep-status").textContent = data.sleepStatus;
  document.querySelector("#power-state").textContent = data.awake ? "Защита от сна активна" : "";
  document.querySelector("#version").textContent = data.version;
  document.querySelector("#update-status").textContent = data.updateMessage;
  render();
}

async function poll() {
  if (exited) return;
  if (!writing) {
    const requested = revision;
    try {
      const data = await api("/api/state");
      if (!writing && !exited && requested === revision) online(data);
    } catch {
      if (writing || exited || requested !== revision) {
        setTimeout(poll, 1500);
        return;
      }
      connection.textContent = "Нет связи с Codex Tool";
      connection.dataset.online = "false";
      save.disabled = exit.disabled = update.disabled = telegramTest.disabled = installHooks.disabled = true;
      if (!state) feedback.textContent = "Открой настройки кликом по значку в трее.";
    }
  }
  setTimeout(poll, 1500);
}

form.addEventListener("input", () => {
  if (!state || writing) return;
  dirty = true;
  telegramTest.disabled = true;
  save.disabled = connection.dataset.online !== "true";
  feedback.textContent = "";
  render();
});

form.addEventListener("submit", async event => {
  event.preventDefault();
  if (!state || writing) return;
  writing = true;
  revision++;
  save.disabled = exit.disabled = true;
  try {
    const data = await api("/api/settings", readForm());
    dirty = false;
    fields.telegramtoken.value = "";
    online(data);
    feedback.textContent = "Настройки сохранены.";
  } catch (error) {
    feedback.textContent = /^\d+$/.test(error.message) ?
      "Не удалось сохранить настройки. Проверь, запущен ли Codex Tool." : error.message;
  } finally {
    writing = false;
    save.disabled = !dirty;
    exit.disabled = false;
    telegramTest.disabled = dirty || !state.telegram.Configured || state.telegram.sending;
  }
});

exit.addEventListener("click", async () => {
  if (writing || !window.confirm("Выйти из Codex Tool?")) return;
  writing = true;
  revision++;
  try {
    await api("/api/exit", {});
    exited = true;
    connection.textContent = "Codex Tool закрыт";
    connection.dataset.online = "false";
    save.disabled = exit.disabled = update.disabled = telegramTest.disabled = true;
    feedback.textContent = "Запусти CodexTool.exe, чтобы снова открыть настройки.";
  } catch {
    feedback.textContent = "Не удалось закрыть Codex Tool.";
  } finally {
    writing = false;
  }
});

update.addEventListener("click", async () => {
  update.disabled = true;
  try { online(await api("/api/update", {})); }
  catch {
    document.querySelector("#update-status").textContent = "Не удалось запустить проверку.";
    update.disabled = false;
  }
});

telegramTest.addEventListener("click", async () => {
  telegramTest.disabled = true;
  try { online(await api("/api/telegram-test", {})); }
  catch { document.querySelector("#telegram-status").textContent = "Не удалось запустить тест."; }
});

installHooks.addEventListener("click", async () => {
  installingHooks = installHooks.disabled = true;
  const notice = document.querySelector("#hook-status");
  try { notice.textContent = (await api("/api/tray-hooks", {})).message; }
  catch (error) { notice.textContent = /^\d+$/.test(error.message) ? "Подключение не удалось." : error.message; }
  finally {
    installingHooks = false;
    installHooks.disabled = connection.dataset.online !== "true";
  }
});

const wakePrompt = [
  "Помоги мне настроить пробуждение моего Windows-ПК из сна через Telegram в Codex Tool.",
  "Сначала спроси, какое устройство остаётся включённым в домашней сети (например ESP32, Raspberry Pi, роутер или второй ПК), его точную модель и подключён ли спящий ПК по Ethernet или Wi-Fi. Если модель платы или сетевого адаптера неизвестна, подскажи, как её узнать.",
  "Дождись моих ответов. Затем напиши код для подходящего устройства, объясни установку и как проверить Wake-on-LAN, пока я рядом с ПК. Для Raspberry Pi или второго ПК учти готовый wake_relay.py в https://github.com/AfonasGa/CodexTool/blob/main/WAKE.md.",
  "Используй переменные для токена Telegram и User ID. Токен я введу на своём устройстве."
].join("\n\n");

document.querySelector("#open-wake-chat").href = "codex://new?prompt=" + encodeURIComponent(wakePrompt);
document.querySelector("#copy-wake-prompt").addEventListener("click", async () => {
  const notice = document.querySelector("#wake-chat-status");
  try {
    await navigator.clipboard.writeText(wakePrompt);
    notice.textContent = "Запрос скопирован. Вставь его в новый чат Codex.";
  } catch {
    notice.textContent = "Браузер запретил копирование. Разреши доступ к буферу обмена и попробуй ещё раз.";
  }
});

poll();
