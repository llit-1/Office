import { renderPlainMarkdown } from "./plainMarkdown";
import {
  complete,
  getModes,
  getUsage,
  login,
  logout,
  refresh,
  userName,
  AuthRequiredError,
  type ChatMessage,
  type Mode,
  type ToolCall,
  type Usage,
} from "./portal";
import { availableTools, runTool, parseArgs, isToolName, WRITE_TOOLS, selectionContext, activeSheetName, type ToolName } from "./excelTools";
import { icons } from "./icons";

const MAX_STEPS = 30; // max model calls per user message
const STORAGE_KEY = "excel-addin-settings";

// The DeepSeek key, the system prompt, models and limits live on the portal server.
interface Settings {
  confirmWrites: boolean;
  mode: string;
}

const defaults: Settings = { confirmWrites: true, mode: "fast" };

function loadSettings(): Settings {
  try {
    const saved = JSON.parse(localStorage.getItem(STORAGE_KEY) ?? "{}");
    return {
      confirmWrites: typeof saved.confirmWrites === "boolean" ? saved.confirmWrites : defaults.confirmWrites,
      mode: typeof saved.mode === "string" && saved.mode ? saved.mode : defaults.mode,
    };
  } catch {
    return { ...defaults };
  }
}

let settings = loadSettings();
let modes: Mode[] = [];
let history: ChatMessage[] = [];
let abort: AbortController | null = null;
let busy = false;

const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;

// Browsers with ES modules get full Markdown; Internet Explorer 11 (Excel 2016) keeps the plain renderer.
let render = renderPlainMarkdown;
if ("noModule" in document.createElement("script")) {
  import("./markdown").then((m) => (render = m.renderMarkdown)).catch(() => undefined);
}

function md(text: string): string {
  return render(text);
}

function scrollDown() {
  const chat = $("chat");
  chat.scrollTop = chat.scrollHeight;
}

/** element.remove() and append() are missing in Internet Explorer 11 (Excel 2016). */
function detach(el: Element | null) {
  if (el && el.parentNode) el.parentNode.removeChild(el);
}

function addEl(cls: string, html = ""): HTMLDivElement {
  detach($("empty"));
  const el = document.createElement("div");
  el.className = cls;
  el.innerHTML = html;
  $("chat").appendChild(el);
  scrollDown();
  return el;
}

function setBusy(b: boolean, status = "") {
  busy = b;
  $<HTMLButtonElement>("send").disabled = b;
  $("composerRow").hidden = !b;
  $("status").textContent = status;
}

// ---------- screens ----------

function showScreen(screen: "loading" | "login" | "chat") {
  $("loading").hidden = screen !== "loading";
  $("login").hidden = screen !== "login";
  const chat = screen === "chat";
  $("chat").hidden = !chat;
  $("composer").hidden = !chat;
  $("actions").hidden = !chat;
  setSettingsOpen(false);
}

/** Settings replace the conversation while open; the conversation stays in the DOM. */
function setSettingsOpen(open: boolean) {
  const chatShown = !$("actions").hidden;
  $("settings").hidden = !open;
  $("chat").hidden = open || !chatShown;
  $("composer").hidden = open || !chatShown;
  document.body.className = open ? "settings-open" : "";
  $("toggleSettings").title = open ? "Закрыть настройки" : "Настройки";
  $("toggleSettings").setAttribute("aria-label", $("toggleSettings").title);
}

function showUsage(u: Usage) {
  const fmt = (n: number) => n.toLocaleString("ru-RU");
  const share = u.limit > 0 ? Math.min(1, u.used / u.limit) : 1;
  const percent = Math.round(share * 100);
  $("usagePercent").textContent = percent === 0 && u.used > 0 ? "< 1 %" : `${percent} %`;
  $("usageBar").style.width = `${share * 100}%`;
  $("usageMeter").className = share >= 1 ? "meter full" : "meter";
  $("usage").textContent = `Израсходовано ${fmt(u.used)} из ${fmt(u.limit)} токенов`;
}

function showUsageError(message: string) {
  $("usagePercent").textContent = "";
  $("usageBar").style.width = "0";
  $("usage").textContent = message;
}

async function enterChat() {
  showScreen("chat");
  $("userName").textContent = userName;
  try {
    showUsage(await getUsage());
    modes = await getModes();
  } catch (e) {
    if (e instanceof AuthRequiredError) return showScreen("login");
    showUsageError((e as Error).message);
  }
  if (modes.length && !modes.some((m) => m.id === settings.mode)) settings.mode = modes[0].id;
}

function requireLogin(message?: string) {
  showScreen("login");
  const err = $("loginError");
  err.hidden = !message;
  $("loginErrorText").textContent = message ?? "";
}

async function submitLogin(e: Event) {
  e.preventDefault();
  const button = $<HTMLButtonElement>("loginButton");
  const err = $("loginError");
  button.disabled = true;
  err.hidden = true;
  try {
    await login($<HTMLInputElement>("loginName").value.trim(), $<HTMLInputElement>("loginPassword").value);
    $<HTMLInputElement>("loginPassword").value = "";
    await enterChat();
  } catch (ex) {
    $("loginErrorText").textContent = (ex as Error).message;
    err.hidden = false;
  } finally {
    button.disabled = false;
  }
}

// ---------- settings UI ----------

function fillSettingsForm() {
  const select = $<HTMLSelectElement>("mode");
  select.innerHTML = "";
  for (const m of modes.length ? modes : [{ id: "fast", title: "Быстро", description: "" }]) {
    const o = document.createElement("option");
    o.value = m.id;
    o.textContent = m.title;
    select.appendChild(o);
  }
  select.value = settings.mode;
  $("modeHint").textContent = modes.find((m) => m.id === select.value)?.description ?? "";
  $<HTMLInputElement>("confirmWrites").checked = settings.confirmWrites;
}

function saveSettings() {
  settings = {
    confirmWrites: $<HTMLInputElement>("confirmWrites").checked,
    mode: $<HTMLSelectElement>("mode").value || defaults.mode,
  };
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(settings));
  } catch {
    /* storage blocked: settings stay for this session */
  }
  setSettingsOpen(false);
}

// ---------- tool call UI ----------

function describeTarget(args: any): string {
  if (!args || typeof args !== "object") return "";
  const where = args.address ?? args.data_address ?? args.name ?? "";
  return [args.sheet, where].filter(Boolean).join("!");
}

const confirmQuestion: Partial<Record<ToolName, string>> = {
  write_range: "Записать данные в книгу?",
  format_range: "Изменить оформление ячеек?",
  clear_range: "Очистить диапазон?",
  manage_sheet: "Изменить листы книги?",
  create_table: "Создать таблицу?",
  create_chart: "Построить диаграмму?",
  sort_range: "Отсортировать диапазон?",
};

function details(cls: string, summary: string): { el: HTMLElement; body: HTMLElement } {
  const el = document.createElement("details");
  el.className = cls;
  el.innerHTML = `<summary>${icons.chevron}${summary}</summary><div></div>`;
  return { el, body: el.querySelector("div") as HTMLElement };
}

function toolCard(call: ToolCall, args: any) {
  const card = addEl("tool");
  card.innerHTML = `<div class="head"><span class="name"></span><span class="target"></span><span class="state">…</span></div>`;
  card.querySelector(".name")!.textContent = call.name;
  card.querySelector(".target")!.textContent = describeTarget(args);
  const state = card.querySelector(".state") as HTMLElement;
  return {
    card,
    done(ok: boolean, label: string, detail?: string) {
      state.innerHTML = ok ? icons.tick : "";
      state.appendChild(document.createTextNode(label));
      state.className = `state ${ok ? "ok" : "err"}`;
      if (detail) {
        const d = details("", "подробности");
        d.body.innerHTML = "<pre></pre>";
        d.body.firstChild!.textContent = detail;
        card.appendChild(d.el);
      }
    },
  };
}

function askConfirm(card: HTMLElement, name: ToolName, args: unknown, signal: AbortSignal): Promise<boolean> {
  return new Promise((resolve) => {
    const head = card.querySelector(".head")!;
    const mark = document.createElement("span");
    mark.innerHTML = icons.edit;
    const pen = mark.firstChild as Element;
    head.insertBefore(pen, head.firstChild);
    card.className = "tool write";
    const ask = document.createElement("p");
    ask.className = "ask";
    ask.textContent = confirmQuestion[name] ?? "Изменить книгу?";
    const more = details("", "что изменится");
    more.body.innerHTML = "<pre></pre>";
    more.body.firstChild!.textContent = JSON.stringify(args, null, 2);
    const box = document.createElement("div");
    box.className = "confirm";
    box.innerHTML = `<button class="primary" type="button">Выполнить</button><button type="button">Отмена</button>`;
    card.appendChild(ask);
    card.appendChild(more.el);
    card.appendChild(box);
    scrollDown();
    const finish = (v: boolean) => {
      detach(pen);
      detach(ask);
      detach(more.el);
      detach(box);
      card.className = "tool";
      resolve(v);
    };
    const [yes, no] = box.querySelectorAll("button");
    yes.addEventListener("click", () => finish(true));
    no.addEventListener("click", () => finish(false));
    signal.addEventListener("abort", () => finish(false), { once: true });
  });
}

async function executeCall(call: ToolCall, signal: AbortSignal): Promise<string> {
  const name = call.name;
  if (!isToolName(name)) return JSON.stringify({ error: `Unknown tool: ${name}` });
  const parsed = parseArgs(name, call.arguments);
  const ui = toolCard(call, parsed.ok ? parsed.args : null);
  if (!parsed.ok) {
    ui.done(false, "ошибка аргументов", parsed.error);
    return JSON.stringify({ error: parsed.error, raw_arguments: call.arguments });
  }
  // Pin the target sheet now, so the change shown for approval is exactly the one
  // executed even if the user switches sheets while the card is open.
  const a = parsed.args;
  const addr: string | undefined = a.address ?? a.data_address;
  if (WRITE_TOOLS.has(name) && name !== "manage_sheet" && !a.sheet && addr && !addr.includes("!")) {
    try {
      a.sheet = await activeSheetName();
      ui.card.querySelector(".target")!.textContent = describeTarget(a);
    } catch {
      ui.done(false, "ошибка", "Не удалось определить активный лист.");
      return JSON.stringify({ error: "Could not resolve the active sheet; pass the sheet name explicitly." });
    }
  }
  if (signal.aborted) {
    ui.done(false, "отменено");
    return JSON.stringify({ error: "Cancelled by the user." });
  }
  if (settings.confirmWrites && WRITE_TOOLS.has(name)) {
    $("status").textContent = "Ждёт подтверждения…";
    const ok = await askConfirm(ui.card, name, parsed.args, signal);
    $("status").textContent = "Работаю…";
    if (!ok) {
      ui.done(false, "отклонено");
      return JSON.stringify({ error: "The user rejected this change. Ask what they want instead." });
    }
  }
  if (signal.aborted) {
    ui.done(false, "отменено");
    return JSON.stringify({ error: "Cancelled by the user." });
  }
  try {
    const result = await runTool(name, parsed.args);
    const text = JSON.stringify(result);
    const isErr = !!(result && typeof result === "object" && "error" in (result as object));
    ui.done(!isErr, isErr ? "ошибка" : "Готово", text.length > 4000 ? text.slice(0, 4000) + "…" : text);
    return text;
  } catch (e: any) {
    const msg = e?.message ?? String(e);
    const code = e?.code ? ` (${e.code})` : "";
    ui.done(false, "ошибка", msg + code);
    return JSON.stringify({ error: `Excel error${code}: ${msg}` });
  }
}

// ---------- main loop ----------

async function send(text: string) {
  if (busy || !text.trim()) return;
  // Take the lock before the first await so a second click can't interleave.
  abort = new AbortController();
  const signal = abort.signal;
  setBusy(true, "Думаю…");
  addEl("msg user").textContent = text;
  const ctxLine = await selectionContext();
  if (signal.aborted) {
    abort = null;
    setBusy(false);
    return;
  }
  history.push({ role: "user", content: ctxLine ? `${ctxLine}\n\n${text}` : text });

  try {
    for (let step = 0; step < MAX_STEPS; step++) {
      const wrap = addEl("msg assistant");
      let reasoningBox: HTMLElement | null = null;
      const body = document.createElement("div");
      wrap.appendChild(body);
      let content = "";
      let pending = false;

      const result = await complete(
        history,
        availableTools(),
        settings.mode,
        {
          onReasoning: (t) => {
            if (!reasoningBox) {
              const d = details("reasoning", "Рассуждения");
              wrap.insertBefore(d.el, body);
              reasoningBox = d.body;
            }
            reasoningBox!.textContent += t;
          },
          onContent: (t) => {
            content += t;
            $("status").textContent = "Пишу…";
            if (!pending) {
              pending = true;
              requestAnimationFrame(() => {
                pending = false;
                body.innerHTML = md(content);
                scrollDown();
              });
            }
          },
        },
        signal,
      );

      history.push(result.message);
      if (result.usage) showUsage(result.usage);
      body.innerHTML = md(result.message.content);
      if (!result.message.content && !reasoningBox) detach(wrap);

      const calls = result.message.toolCalls ?? [];
      if (!calls.length) break;

      $("status").textContent = "Работаю с книгой…";
      for (const call of calls) {
        const out = signal.aborted
          ? JSON.stringify({ error: "Cancelled by the user." })
          : await executeCall(call, signal);
        history.push({ role: "tool", toolCallId: call.id, content: out });
      }
      if (signal.aborted) break;
      if (step === MAX_STEPS - 1) addEl("msg error", `Остановлено после ${MAX_STEPS} шагов. Напишите «продолжай», чтобы продолжить.`);
      $("status").textContent = "Думаю…";
    }
  } catch (e: any) {
    repairHistory();
    if (signal.aborted || e?.name === "AbortError") {
      addEl("msg error", "Остановлено.");
    } else if (e instanceof AuthRequiredError) {
      addEl("msg error", "Сессия портала закончилась. Войдите снова и повторите вопрос.");
      requireLogin();
    } else {
      addEl("msg error").textContent = `Ошибка: ${e?.message ?? e}`;
    }
  } finally {
    abort = null;
    setBusy(false);
  }
}

/** After an interrupted step, make sure every tool call has a tool result. */
function repairHistory() {
  const answered = new Set(history.flatMap((m) => (m.role === "tool" ? [m.toolCallId] : [])));
  const last = [...history].reverse().find((m) => m.role === "assistant");
  if (last?.role === "assistant")
    for (const c of last.toolCalls ?? [])
      if (!answered.has(c.id)) history.push({ role: "tool", toolCallId: c.id, content: JSON.stringify({ error: "Cancelled." }) });
}

let emptyChatHtml = "";

/** Clears the conversation in place: a reload would lose the in-memory sign-in. */
function newChat() {
  abort?.abort();
  history = [];
  $("chat").innerHTML = emptyChatHtml;
  wireSuggestions();
}

function wireSuggestions() {
  const input = $<HTMLTextAreaElement>("input");
  document.querySelectorAll<HTMLButtonElement>(".suggest").forEach((b) =>
    b.addEventListener("click", () => {
      if (busy) return;
      input.value = "";
      void send((b.querySelector("span") ?? b).textContent ?? "");
    }),
  );
}

// ---------- wiring ----------

Office.onReady(async () => {
  emptyChatHtml = $("chat").innerHTML;
  const input = $<HTMLTextAreaElement>("input");
  const submit = () => {
    const t = input.value;
    if (busy || !t.trim()) return;
    input.value = "";
    void send(t);
  };
  $("send").addEventListener("click", submit);
  input.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && !e.shiftKey && !e.isComposing) {
      e.preventDefault();
      submit();
    }
  });
  $("stop").addEventListener("click", () => abort?.abort());
  $("toggleSettings").addEventListener("click", () => {
    const open = $("settings").hidden;
    if (open) fillSettingsForm();
    setSettingsOpen(open);
  });
  // Internet Explorer 11 has no <details>: toggle the open attribute by hand.
  if (!("open" in document.createElement("details"))) {
    $("chat").addEventListener("click", (e) => {
      // parentNode, not parentElement: SVG nodes have no parentElement in IE11.
      let el = e.target as Element | null;
      while (el && el.tagName !== "SUMMARY") el = el.parentNode as Element | null;
      const d = el?.parentNode as Element | undefined;
      if (!d) return;
      if (d.hasAttribute("open")) d.removeAttribute("open");
      else d.setAttribute("open", "");
    });
  }
  $("mode").addEventListener("change", () => {
    $("modeHint").textContent = modes.find((m) => m.id === $<HTMLSelectElement>("mode").value)?.description ?? "";
  });
  $("saveSettings").addEventListener("click", saveSettings);
  $("newChat").addEventListener("click", newChat);
  $("login").addEventListener("submit", (e) => void submitLogin(e));
  $("logout").addEventListener("click", async () => {
    newChat();
    await logout();
    requireLogin();
  });
  wireSuggestions();

  // The portal session cookie (if any) gives a token without asking for the password.
  showScreen("loading");
  if (await refresh()) await enterChat();
  else requireLogin();
});
