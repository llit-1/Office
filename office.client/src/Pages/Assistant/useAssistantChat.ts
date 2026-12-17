import { useCallback, useEffect, useRef, useState } from "react";
import { useNotifications } from "@toolpad/core";
import { callApi, getFriendlyErrorMessage } from "../../Services/api";
import {
  DEFAULT_MODE,
  deleteAssistantChat,
  fetchAssistantChat,
  fetchAssistantChats,
  fetchAssistantModes,
  fetchAssistantUsage,
  streamAssistantMessage,
  uploadAssistantAttachment,
} from "./assistant.api";
import type { AssistantAttachment, AssistantChatListItem, AssistantMessage, AssistantMode, AssistantUsage } from "./assistant.types";

/** Файл в поле ввода: пока читается на сервере, у него ещё нет id. */
export type PendingFile =
  | { key: string; status: "uploading"; fileName: string }
  | { key: string; status: "ready"; fileName: string; attachment: AssistantAttachment };

/** Совпадает с Assistant:MaxAttachmentBytes на сервере: файл больше даже не отправляется. */
export const MAX_ATTACHMENT_BYTES = 25 * 1024 * 1024;
const DRAFT_MESSAGE_ID = -1;
const STREAMING_MESSAGE_ID = -2;

function nowIso() {
  return new Date().toISOString();
}

export function useAssistantChat() {
  const notifications = useNotifications();
  const [chats, setChats] = useState<AssistantChatListItem[]>([]);
  const [chatsLoading, setChatsLoading] = useState(true);
  const [activeChatId, setActiveChatId] = useState<number | null>(null);
  const [messages, setMessages] = useState<AssistantMessage[]>([]);
  const [chatLoading, setChatLoading] = useState(false);
  const [usage, setUsage] = useState<AssistantUsage | null>(null);
  const [files, setFiles] = useState<PendingFile[]>([]);
  const [sending, setSending] = useState(false);
  const [modes, setModes] = useState<AssistantMode[]>([]);
  /** Режим текущего чата; новый выбор уходит с ближайшим сообщением и запоминается у чата. */
  const [mode, setMode] = useState(DEFAULT_MODE);
  /** Что ассистент делает до первых слов ответа, например ищет в библиотеке знаний. */
  const [status, setStatus] = useState<string | null>(null);
  const abortRef = useRef<AbortController | null>(null);
  const fileKeyRef = useRef(0);

  const loadChats = useCallback(async () => {
    const result = await callApi(fetchAssistantChats(), { notifications });
    if (result.ok) setChats(result.data);
    setChatsLoading(false);
  }, [notifications]);

  const loadModes = useCallback(async () => {
    const result = await callApi(fetchAssistantModes(), { errorNotification: false });
    if (result.ok) setModes(result.data);
  }, []);

  const loadUsage = useCallback(async () => {
    const result = await callApi(fetchAssistantUsage(), { errorNotification: false });
    if (result.ok) setUsage(result.data);
  }, []);

  useEffect(() => {
    void loadChats();
    void loadUsage();
    void loadModes();
    return () => abortRef.current?.abort();
  }, [loadChats, loadModes, loadUsage]);

  const openChat = useCallback(async (chatId: number | null) => {
    if (sending) return;

    setActiveChatId(chatId);
    setMessages([]);
    if (chatId === null) {
      setMode(DEFAULT_MODE);
      return;
    }

    setChatLoading(true);
    const result = await callApi(fetchAssistantChat(chatId), { notifications });
    setChatLoading(false);
    if (result.ok) {
      setMessages(result.data.messages);
      setMode(result.data.mode);
    }
  }, [notifications, sending]);

  const removeChat = useCallback(async (chatId: number) => {
    const result = await callApi(deleteAssistantChat(chatId), { notifications });
    if (!result.ok) return;

    setChats((current) => current.filter((chat) => chat.id !== chatId));
    if (activeChatId === chatId) {
      setActiveChatId(null);
      setMessages([]);
    }
  }, [activeChatId, notifications]);

  const addFiles = useCallback((selected: readonly File[]) => {
    for (const file of selected) {
      if (file.size > MAX_ATTACHMENT_BYTES) {
        notifications.show(`${file.name}: файл больше ${MAX_ATTACHMENT_BYTES / 1024 / 1024} МБ.`, {
          severity: "error",
          autoHideDuration: 6000,
        });
        continue;
      }

      const key = `file-${fileKeyRef.current++}`;
      setFiles((current) => [...current, { key, status: "uploading", fileName: file.name }]);

      void uploadAssistantAttachment(file)
        .then((attachment) => {
          setFiles((current) => current.map((item) => (item.key === key
            ? { key, status: "ready", fileName: attachment.fileName, attachment }
            : item)));
        })
        .catch((error: unknown) => {
          setFiles((current) => current.filter((item) => item.key !== key));
          notifications.show(`${file.name}: ${getFriendlyErrorMessage(error, "не удалось прочитать файл")}`, {
            severity: "error",
            autoHideDuration: 6000,
          });
        });
    }
  }, [notifications]);

  const removeFile = useCallback((key: string) => {
    setFiles((current) => current.filter((item) => item.key !== key));
  }, []);

  const stop = useCallback(() => {
    abortRef.current?.abort();
  }, []);

  /** true, если сообщение ушло: тогда поле ввода очищается. */
  const send = useCallback(async (text: string) => {
    const trimmed = text.trim();
    const attachments = files.flatMap((item) => (item.status === "ready" ? [item.attachment] : []));
    if (sending || files.some((item) => item.status === "uploading")) return false;
    if (!trimmed && attachments.length === 0) return false;

    const abort = new AbortController();
    abortRef.current = abort;
    setSending(true);
    setFiles([]);
    setMessages((current) => [
      ...current,
      { id: DRAFT_MESSAGE_ID, role: "user", content: trimmed, createdAtUtc: nowIso(), attachments, files: [] },
      { id: STREAMING_MESSAGE_ID, role: "assistant", content: "", createdAtUtc: nowIso(), attachments: [], files: [] },
    ]);

    const appendToAnswer = (piece: string) => setMessages((current) => current.map((message) => (
      message.id === STREAMING_MESSAGE_ID ? { ...message, content: message.content + piece } : message
    )));
    const settleAnswer = (messageId: number | null) => setMessages((current) => current.flatMap((message) => {
      if (message.id !== STREAMING_MESSAGE_ID) return [message];
      if (!message.content && message.files.length === 0) return [];
      return [{ ...message, id: messageId ?? Date.now() }];
    }));

    let started = false;
    let usageReceived = false;
    try {
      await streamAssistantMessage(
        {
          chatId: activeChatId,
          text: trimmed,
          attachmentIds: attachments.map((attachment) => attachment.id),
          // Режим, закрытый администратором, заменяется первым доступным: его же показывает ModeSelect.
          mode: modes.length > 0 && !modes.some((item) => item.id === mode) ? modes[0].id : mode,
        },
        {
          signal: abort.signal,
          onEvent: (event) => {
            switch (event.type) {
              case "start":
                started = true;
                setActiveChatId(event.chatId);
                setMessages((current) => current.map((message) => (
                  message.id === DRAFT_MESSAGE_ID ? { ...message, id: event.userMessageId } : message
                )));
                setChats((current) => [
                  { id: event.chatId, title: event.title, updatedAtUtc: nowIso() },
                  ...current.filter((chat) => chat.id !== event.chatId),
                ]);
                break;
              case "delta":
                setStatus(null);
                appendToAnswer(event.text);
                break;
              case "status":
                setStatus(event.text);
                break;
              case "file":
                setMessages((current) => current.map((message) => (
                  message.id === STREAMING_MESSAGE_ID ? { ...message, files: [...message.files, event.file] } : message
                )));
                break;
              case "done":
                settleAnswer(event.messageId);
                setUsage(event.usage);
                usageReceived = true;
                break;
              case "error":
                settleAnswer(event.messageId);
                notifications.show(event.message, { severity: "error", autoHideDuration: 8000 });
                break;
            }
          },
        },
      );
    } catch (error: unknown) {
      if (abort.signal.aborted) {
        // Сервер дочитает и сохранит ответ сам, здесь остаётся то, что успело прийти.
        settleAnswer(null);
      } else {
        // Вопрос не дошёл до сервера: возвращаем как было, файлы обратно в поле ввода.
        setMessages((current) => current.filter((message) => message.id !== STREAMING_MESSAGE_ID
          && (started || message.id !== DRAFT_MESSAGE_ID)));
        if (!started) {
          setFiles(attachments.map((attachment) => ({
            key: `file-${fileKeyRef.current++}`,
            status: "ready",
            fileName: attachment.fileName,
            attachment,
          })));
        }
        notifications.show(getFriendlyErrorMessage(error, "Не удалось отправить сообщение."), {
          severity: "error",
          autoHideDuration: 8000,
        });
        setSending(false);
        setStatus(null);
        abortRef.current = null;
        return started;
      }
    }

    setSending(false);
    setStatus(null);
    abortRef.current = null;
    // Остаток приходит в конце потока; после ошибки или остановки его надо спросить отдельно.
    if (!usageReceived) void loadUsage();
    return true;
  }, [activeChatId, files, loadUsage, mode, modes, notifications, sending]);

  return {
    chats,
    chatsLoading,
    activeChatId,
    messages,
    chatLoading,
    usage,
    files,
    sending,
    status,
    modes,
    mode,
    setMode,
    openChat,
    removeChat,
    addFiles,
    removeFile,
    send,
    stop,
  };
}
