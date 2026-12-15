import { marked } from "marked";
import DOMPurify from "dompurify";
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
import { toolDefs, runTool, parseArgs, isToolName, WRITE_TOOLS, selectionContext, activeSheetName } from "./excelTools";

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

function md(text: string): string {
  // No images, media, forms or inline styles: model output must not be able to
  // load remote resources (which could leak workbook data via URLs).
  const html = DOMPurify.sanitize(marked.parse(text, { async: false }) as string, {
    FORBID_TAGS: ["img", "image", "svg", "video", "audio", "source", "picture", "iframe", "object", "embed", "form", "input", "style", "link"],
    FORBID_ATTR: ["style", "srcset", "background", "poster"],
  });
  return html;
}

function scrollDown() {
  const chat = $("chat");
  chat.scrollTop = chat.scrollHeight;
}

function addEl(cls: string, html = ""): HTMLDivElement {
  $("empty")?.remove();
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
  $("stop").hidden = !b;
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
  if (!chat) $("settings").hidden = true;
}

function formatUsage(u: Usage): string {
  const fmt = (n: number) => n.toLocaleString("ru-RU");
  return `Лимит на месяц: израсходовано ${fmt(u.used)} из ${fmt(u.limit)} токенов.`;
}

async function enterChat() {
  showScreen("chat");
  $("userName").textContent = userName;
  try {
    $("usage").textContent = formatUsage(await getUsage());
    modes = await getModes();
  } catch (e) {
    if (e instanceof AuthRequiredError) return showScreen("login");
    $("usage").textContent = (e as Error).message;
  }
  if (modes.length && !modes.some((m) => m.id === settings.mode)) settings.mode = modes[0].id;
}

function requireLogin(message?: string) {
  showScreen("login");
  const err = $("loginError");
  err.hidden = !message;
  err.textContent = message ?? "";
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
    err.textContent = (ex as Error).message;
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
  localStorage.setItem(STORAGE_KEY, JSON.stringify(settings));
  $("settings").hidden = true;
}

// ---------- tool call UI ----------

function describeTarget(args: any): string {
  if (!args || typeof args !== "object") return "";
  const where = args.address ?? args.data_address ?? args.name ?? "";
  return [args.sheet, where].filter(Boolean).join("!");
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
      state.textContent = label;
      state.className = `state ${ok ? "ok" : "err"}`;
      if (detail) {
        const d = document.createElement("details");
        d.innerHTML = "<summary>подробности</summary><pre></pre>";
        d.querySelector("pre")!.textContent = detail;
        card.appendChild(d);
      }
    },
  };
}

function askConfirm(card: HTMLElement, args: unknown, signal: AbortSignal): Promise<boolean> {
  return new Promise((resolve) => {
    const pre = document.createElement("pre");
    pre.textContent = JSON.stringify(args, null, 2);
    const box = document.createElement("div");
    box.className = "confirm";
    box.innerHTML = `<button class="primary">Применить</button><button>Отклонить</button>`;
    card.append(pre, box);
    scrollDown();
    const finish = (v: boolean) => {
      pre.remove();
      box.remove();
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
    const ok = await askConfirm(ui.card, parsed.args, signal);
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
    ui.done(!isErr, isErr ? "ошибка" : "✓", text.length > 4000 ? text.slice(0, 4000) + "…" : text);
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
        toolDefs,
        settings.mode,
        {
          onReasoning: (t) => {
            if (!reasoningBox) {
              const d = document.createElement("details");
              d.className = "reasoning";
              d.innerHTML = "<summary>Рассуждения</summary><div></div>";
              wrap.insertBefore(d, body);
              reasoningBox = d.querySelector("div");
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
      if (result.usage) $("usage").textContent = formatUsage(result.usage);
      body.innerHTML = md(result.message.content);
      if (!result.message.content && !reasoningBox) wrap.remove();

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
      void send(b.textContent ?? "");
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
    fillSettingsForm();
    $("settings").hidden = !$("settings").hidden;
  });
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
