import { ApiError, del, get, getAccessToken, getApiBaseUrl, post, put, refreshSession, setAccessToken } from "../../Services/api";
import type {
  AssistantAttachment,
  AssistantChat,
  AssistantChatListItem,
  AssistantMode,
  AssistantQuotas,
  AssistantSendRequest,
  AssistantStreamEvent,
  AssistantUsage,
} from "./assistant.types";

const BASE = "/Assistant";
const UPLOAD_TIMEOUT_MS = 2 * 60_000;
export const DEFAULT_MODE = "fast";

export function fetchAssistantChats() {
  return get<AssistantChatListItem[]>(`${BASE}/chats`);
}

export async function fetchAssistantChat(chatId: number): Promise<AssistantChat> {
  const chat = await get<AssistantChat>(`${BASE}/chats/${chatId}`);
  // Сервер до файлов ответа и режимов полей files и mode не присылал.
  return {
    ...chat,
    mode: chat.mode ?? DEFAULT_MODE,
    messages: chat.messages.map((message) => ({ ...message, files: message.files ?? [] })),
  };
}

export function fetchAssistantModes() {
  return get<AssistantMode[]>(`${BASE}/modes`);
}

export function deleteAssistantChat(chatId: number) {
  return del<void>(`${BASE}/chats/${chatId}`);
}

export function downloadAssistantFile(fileId: number) {
  return get<Blob>(`${BASE}/files/${fileId}`, { responseType: "blob" });
}

export function fetchAssistantUsage() {
  return get<AssistantUsage>(`${BASE}/usage`);
}

export function uploadAssistantAttachment(file: File) {
  const form = new FormData();
  form.append("file", file);
  return post<AssistantAttachment>(`${BASE}/attachments`, form, {
    headers: { "Content-Type": "multipart/form-data" },
    timeout: UPLOAD_TIMEOUT_MS,
  });
}

export function fetchAssistantQuotas() {
  return get<AssistantQuotas>(`${BASE}/quotas`);
}

export function saveAssistantQuota(userId: number, monthlyTokenLimit: number | null) {
  return put<void>(`${BASE}/quotas/${userId}`, { monthlyTokenLimit });
}

/** Пустой список возвращает пользователю режимы по ролям. */
export function saveAssistantModels(userId: number, models: string[]) {
  return put<void>(`${BASE}/quotas/${userId}/models`, { models });
}

function isStreamEvent(value: unknown): value is AssistantStreamEvent {
  return typeof value === "object" && value !== null && "type" in value
    && ["start", "delta", "status", "file", "done", "error"].includes(String((value as { type: unknown }).type));
}

async function readErrorMessage(response: Response) {
  try {
    const body: unknown = await response.json();
    if (typeof body === "object" && body !== null && "message" in body && typeof body.message === "string") {
      return body.message;
    }
  } catch {
    // тело не JSON, ниже общий текст
  }

  return response.status === 403 ? "Нет доступа к ИИ-ассистенту." : "Не удалось отправить сообщение.";
}

function postStream(request: AssistantSendRequest, signal: AbortSignal) {
  const token = getAccessToken();
  return fetch(`${getApiBaseUrl().replace(/\/+$/, "")}${BASE}/messages`, {
    method: "POST",
    credentials: "include",
    headers: {
      "Content-Type": "application/json",
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
    body: JSON.stringify(request),
    signal,
  });
}

/**
 * Отправляет сообщение и отдаёт ответ по кускам. Поток читается через fetch: axios в браузере
 * не умеет отдавать тело частями. Устаревший токен обновляется один раз, как в Services/api.
 */
export async function streamAssistantMessage(
  request: AssistantSendRequest,
  options: { signal: AbortSignal; onEvent: (event: AssistantStreamEvent) => void },
) {
  let response = await postStream(request, options.signal);
  if (response.status === 401) {
    const session = await refreshSession();
    if (!session?.token) throw new ApiError("Сессия истекла, войдите заново.", 401);
    setAccessToken(session.token);
    response = await postStream(request, options.signal);
  }

  if (!response.ok || !response.body) {
    throw new ApiError(await readErrorMessage(response), response.status);
  }

  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  const emit = (line: string) => {
    if (!line.trim()) return;
    const parsed: unknown = JSON.parse(line);
    if (isStreamEvent(parsed)) options.onEvent(parsed);
  };

  while (true) {
    const { value, done } = await reader.read();
    buffer += decoder.decode(value, { stream: !done });
    const lines = buffer.split("\n");
    buffer = lines.pop() ?? "";
    lines.forEach(emit);
    if (done) break;
  }

  emit(buffer);
}
