import { useEffect, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import AttachFileRoundedIcon from "@mui/icons-material/AttachFileRounded";
import SendRoundedIcon from "@mui/icons-material/SendRounded";
import StopRoundedIcon from "@mui/icons-material/StopRounded";
import type { PendingFile } from "../useAssistantChat";
import FileTile from "./FileTile";
import styles from "../Assistant.module.css";

const ACCEPTED_FILES = ".xlsx,.xlsm,.xls,.docx,.docm,.doc,.pdf,.txt,.csv,.md,.json,.xml";
const MAX_HEIGHT_PX = 240;

/** Текст, который надо подставить в поле: id меняется на каждый клик, даже по тому же примеру. */
export type ComposerPrefill = { id: number; text: string };

type ComposerProps = {
  prefill: ComposerPrefill | null;
  files: PendingFile[];
  sending: boolean;
  limitReached: boolean;
  onAddFiles: (files: File[]) => void;
  onRemoveFile: (key: string) => void;
  onSend: (text: string) => Promise<boolean>;
  onStop: () => void;
};

export default function Composer({ prefill, files, sending, limitReached, onAddFiles, onRemoveFile, onSend, onStop }: ComposerProps) {
  const [text, setText] = useState("");
  const fileInputRef = useRef<HTMLInputElement | null>(null);
  const textareaRef = useRef<HTMLTextAreaElement | null>(null);
  const uploading = files.some((file) => file.status === "uploading");
  const canSend = !sending && !uploading && !limitReached && (text.trim().length > 0 || files.length > 0);

  useEffect(() => {
    if (!prefill) return;
    setText(prefill.text);
    const textarea = textareaRef.current;
    requestAnimationFrame(() => {
      resize();
      textarea?.focus();
      textarea?.setSelectionRange(prefill.text.length, prefill.text.length);
    });
  }, [prefill]);

  const resize = () => {
    const textarea = textareaRef.current;
    if (!textarea) return;
    textarea.style.height = "auto";
    textarea.style.height = `${Math.min(textarea.scrollHeight, MAX_HEIGHT_PX)}px`;
  };

  const submit = async () => {
    if (!canSend) return;

    const sentText = text;
    setText("");
    requestAnimationFrame(resize);

    const accepted = await onSend(sentText);
    if (!accepted) setText((current) => current || sentText);
  };

  const handleSubmit = (event: FormEvent) => {
    event.preventDefault();
    void submit();
  };

  const handleKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing) {
      event.preventDefault();
      void submit();
    }
  };

  return (
    <form className={styles.composer} onSubmit={handleSubmit}>
      {files.length > 0 ? (
        <div className={styles.composerFiles}>
          {files.map((file) => (
            <FileTile
              key={file.key}
              fileName={file.fileName}
              uploading={file.status === "uploading"}
              charCount={file.status === "ready" ? file.attachment.charCount : undefined}
              truncated={file.status === "ready" && file.attachment.truncated}
              onRemove={() => onRemoveFile(file.key)}
            />
          ))}
        </div>
      ) : null}

      <div className={styles.composerRow}>
        <button
          type="button"
          className={styles.iconButton}
          onClick={() => fileInputRef.current?.click()}
          disabled={sending}
          aria-label="Прикрепить файл"
          title="Excel, Word, PDF или текст"
        >
          <AttachFileRoundedIcon />
        </button>
        <input
          ref={fileInputRef}
          type="file"
          multiple
          hidden
          accept={ACCEPTED_FILES}
          data-testid="assistant-file-input"
          onChange={(event) => {
            onAddFiles(Array.from(event.target.files ?? []));
            event.target.value = "";
          }}
        />

        <textarea
          ref={textareaRef}
          className={styles.composerInput}
          rows={1}
          value={text}
          placeholder={limitReached ? "Лимит на этот месяц исчерпан" : "Спросите или прикрепите файл"}
          aria-label="Сообщение"
          disabled={limitReached}
          onChange={(event) => {
            setText(event.target.value);
            resize();
          }}
          onKeyDown={handleKeyDown}
        />

        {sending ? (
          <button type="button" className={styles.iconButton} data-variant="primary" onClick={onStop} aria-label="Остановить">
            <StopRoundedIcon />
          </button>
        ) : (
          <button type="submit" className={styles.iconButton} data-variant="primary" disabled={!canSend} aria-label="Отправить">
            <SendRoundedIcon />
          </button>
        )}
      </div>
    </form>
  );
}
