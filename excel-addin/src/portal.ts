// Talks to the portal (same origin as the panel): login/refresh like the portal's own
// client, and model completions through /api/excel-addin. The DeepSeek key, modes and
// monthly limits live on the server; the panel never sees the key.

export interface ToolCall {
  id: string;
  name: string;
  arguments: string;
}

/** Conversation message in the shape the server expects. */
export type ChatMessage =
  | { role: "user"; content: string }
  | { role: "assistant"; content: string; reasoning?: string; toolCalls?: ToolCall[] }
  | { role: "tool"; content: string; toolCallId: string };

export interface ToolDef {
  name: string;
  description: string;
  parameters: Record<string, unknown>;
}

export interface Usage {
  used: number;
  limit: number;
}

export interface Mode {
  id: string;
  title: string;
  description: string;
}

export class AuthRequiredError extends Error {
  constructor() {
    super("Нужно войти в портал.");
  }
}

export class PortalError extends Error {
  constructor(public status: number, message: string) {
    super(message);
  }
}

const API = "/api";
let token: string | null = null;
let refreshing: Promise<boolean> | null = null;
// Bumped on logout: a refresh that was already in flight must not sign the user back in.
let generation = 0;
export let userName = "";

async function messageOf(res: Response, fallback: string): Promise<string> {
  try {
    const body = await res.json();
    if (typeof body?.message === "string" && body.message) return body.message;
  } catch {
    /* not JSON */
  }
  return fallback;
}

/** Uses the HttpOnly refresh cookie to get a new access token. One refresh at a time. */
export function refresh(): Promise<boolean> {
  refreshing ??= (async () => {
    const started = generation;
    try {
      const res = await fetch(`${API}/Authorization/refresh`, { method: "POST", credentials: "same-origin" });
      if (started !== generation) return false;
      if (!res.ok) {
        token = null;
        return false;
      }
      const answer = await res.json();
      if (started !== generation) return false;
      token = answer.token ?? null;
      userName = answer.fullName ?? "";
      return !!token;
    } catch {
      return false;
    } finally {
      refreshing = null;
    }
  })();
  return refreshing;
}

export async function login(loginName: string, password: string): Promise<void> {
  const res = await fetch(`${API}/Authorization/login`, {
    method: "POST",
    credentials: "same-origin",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ login: loginName, password }),
  });
  if (!res.ok) throw new PortalError(res.status, await messageOf(res, "Не удалось войти."));
  const answer = await res.json();
  if (!answer.token) throw new PortalError(res.status, "Не удалось войти.");
  token = answer.token;
  userName = answer.fullName ?? loginName;
}

export async function logout(): Promise<void> {
  generation++;
  refreshing = null;
  token = null;
  userName = "";
  await fetch(`${API}/Authorization/logout`, { method: "POST", credentials: "same-origin" }).catch(() => undefined);
}

/** fetch with the access token; on 401 refreshes once and retries. */
async function authFetch(path: string, init: RequestInit = {}): Promise<Response> {
  const send = () =>
    fetch(`${API}${path}`, {
      ...init,
      credentials: "same-origin",
      headers: { ...(init.headers as Record<string, string>), Authorization: `Bearer ${token ?? ""}` },
    });
  if (!token && !(await refresh())) throw new AuthRequiredError();
  let res = await send();
  if (res.status === 401) {
    if (!(await refresh())) throw new AuthRequiredError();
    res = await send();
    if (res.status === 401) throw new AuthRequiredError();
  }
  if (res.status === 403) throw new PortalError(403, "Нет доступа: нужна роль «ИИ-ассистент» в портале.");
  return res;
}

export async function getUsage(): Promise<Usage> {
  const res = await authFetch("/excel-addin/usage");
  if (!res.ok) throw new PortalError(res.status, await messageOf(res, "Не удалось получить лимит."));
  return res.json();
}

export async function getModes(): Promise<Mode[]> {
  const res = await authFetch("/assistant/modes");
  if (!res.ok) return [];
  return res.json();
}

export interface CompletionResult {
  message: Extract<ChatMessage, { role: "assistant" }>;
  usage?: Usage;
}

/**
 * One model answer, streamed as NDJSON events: reasoning/text deltas, tool_calls,
 * then done (or error). The result is returned only after done.
 */
export async function complete(
  messages: ChatMessage[],
  tools: ToolDef[],
  mode: string,
  handlers: { onReasoning?: (t: string) => void; onContent?: (t: string) => void },
  signal?: AbortSignal,
): Promise<CompletionResult> {
  const res = await authFetch("/excel-addin/completions", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ messages, tools, mode }),
    signal,
  });
  if (!res.ok) throw new PortalError(res.status, await messageOf(res, `Ошибка портала (${res.status}).`));

  let content = "";
  let reasoning = "";
  let toolCalls: ToolCall[] = [];
  let done: { usage?: Usage } | null = null;

  const handle = (line: string) => {
    let ev: any;
    try {
      ev = JSON.parse(line);
    } catch {
      throw new PortalError(0, "Портал прислал повреждённый ответ. Попробуйте ещё раз.");
    }
    switch (ev.type) {
      case "reasoning":
        reasoning += ev.text;
        handlers.onReasoning?.(ev.text);
        break;
      case "text":
        content += ev.text;
        handlers.onContent?.(ev.text);
        break;
      case "tool_calls":
        toolCalls = (ev.calls ?? []).map((c: any) => ({ id: String(c.id), name: String(c.name), arguments: String(c.arguments ?? "") }));
        break;
      case "error":
        throw new PortalError(0, ev.message || "Не удалось получить ответ.");
      case "done":
        done = { usage: ev.usage };
        break;
    }
  };

  // Internet Explorer 11 (Excel 2016) cannot read a response as a stream: there the answer
  // arrives whole when the model has finished.
  if (!res.body || typeof TextDecoder === "undefined") {
    for (const line of (await res.text()).split("\n")) if (line.trim()) handle(line.trim());
    return finish();
  }

  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  while (true) {
    const { done: eof, value } = await reader.read();
    if (eof) break;
    buffer += decoder.decode(value, { stream: true });
    let nl: number;
    while ((nl = buffer.indexOf("\n")) >= 0) {
      const line = buffer.slice(0, nl).trim();
      buffer = buffer.slice(nl + 1);
      if (line) handle(line);
    }
  }
  if (buffer.trim()) handle(buffer.trim());
  return finish();

  function finish(): CompletionResult {
    if (!done) throw new PortalError(0, "Связь с порталом оборвалась. Попробуйте ещё раз.");
    const message: CompletionResult["message"] = { role: "assistant", content };
    if (reasoning) message.reasoning = reasoning;
    if (toolCalls.length) message.toolCalls = toolCalls;
    return { message, usage: (done as { usage?: Usage }).usage };
  }
}
