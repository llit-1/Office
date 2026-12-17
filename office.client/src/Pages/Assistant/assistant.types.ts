export type AssistantChatListItem = {
  id: number;
  title: string;
  updatedAtUtc: string;
};

export type AssistantAttachment = {
  id: number;
  fileName: string;
  charCount: number;
  truncated: boolean;
};

/** Файл, который ассистент собрал в ответ: xlsx, docx или csv. */
export type AssistantGeneratedFile = {
  id: number;
  fileName: string;
  sizeBytes: number;
};

export type AssistantMessageRole = "user" | "assistant";

export type AssistantMessage = {
  id: number;
  role: AssistantMessageRole;
  content: string;
  createdAtUtc: string;
  attachments: AssistantAttachment[];
  files: AssistantGeneratedFile[];
};

export type AssistantChat = {
  id: number;
  title: string;
  /** Режим ответа чата: ключ из списка режимов. */
  mode: string;
  messages: AssistantMessage[];
};

/** Режим ответа, доступный пользователю: «Быстро», «Думать», «Глубоко». */
export type AssistantMode = {
  id: string;
  title: string;
  description: string;
};

export type AssistantUsage = {
  used: number;
  limit: number;
  month: string;
};

export type AssistantQuotaRow = {
  userId: number;
  login: string;
  fullName: string;
  used: number;
  limit: number;
  isPersonal: boolean;
  /** null: личного списка нет, режимы по ролям. */
  allowedModels?: string[] | null;
};

/** Модель из настроек сервера и режимы, которые на ней работают. */
export type AssistantModelOption = {
  id: string;
  modes: string;
};

export type AssistantQuotas = {
  defaultLimit: number;
  month: string;
  users: AssistantQuotaRow[];
  models?: AssistantModelOption[];
};

/** Строки потока NDJSON от сервера при отправке сообщения. */
export type AssistantStreamEvent =
  | { type: "start"; chatId: number; title: string; userMessageId: number }
  | { type: "delta"; text: string }
  | { type: "status"; text: string }
  | { type: "file"; file: AssistantGeneratedFile }
  | { type: "done"; messageId: number | null; tokensUsed: number; usage: AssistantUsage }
  | { type: "error"; message: string; messageId: number | null };

export type AssistantSendRequest = {
  chatId: number | null;
  text: string;
  attachmentIds: number[];
  mode: string;
};
