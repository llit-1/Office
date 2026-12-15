import { useEffect, useRef } from "react";
import LoadingSpinner from "../../../Components/LoadingSpinner/LoadingSpinner";
import type { AssistantMessage } from "../assistant.types";
import Capabilities from "./Capabilities";
import type { PortalSections } from "./Capabilities";
import FileTile from "./FileTile";
import GeneratedFileTile from "./GeneratedFileTile";
import Markdown from "./Markdown";
import styles from "../Assistant.module.css";

type MessageListProps = {
  messages: AssistantMessage[];
  loading: boolean;
  sending: boolean;
  status: string | null;
  sections: PortalSections;
  onExample: (text: string) => void;
};

export default function MessageList({ messages, loading, sending, status, sections, onExample }: MessageListProps) {
  const endRef = useRef<HTMLDivElement | null>(null);
  const lastContent = messages[messages.length - 1]?.content;

  useEffect(() => {
    endRef.current?.scrollIntoView?.({ block: "end" });
  }, [messages.length, lastContent]);

  if (loading) {
    return <div className={styles.messagesEmpty}><LoadingSpinner /></div>;
  }

  if (messages.length === 0) {
    return <Capabilities sections={sections} onExample={onExample} />;
  }

  return (
    <div className={styles.messages} aria-live="polite">
      <div className={styles.thread}>
        {messages.map((message, index) => {
          const isAnswerInProgress = sending && index === messages.length - 1 && message.role === "assistant";
          const typing = isAnswerInProgress ? (
            <span className={styles.progress} role="status" aria-label={status ?? "Ассистент пишет ответ"}>
              <span className={styles.typing} aria-hidden="true" />
              {status ? <span className={styles.progressText}>{status}</span> : null}
            </span>
          ) : null;

          return (
            <article key={message.id} className={styles.message} data-role={message.role}>
              {message.attachments.length > 0 ? (
                <div className={styles.messageFiles}>
                  {message.attachments.map((attachment) => (
                    <FileTile key={attachment.id} fileName={attachment.fileName} charCount={attachment.charCount} truncated={attachment.truncated} />
                  ))}
                </div>
              ) : null}

              {message.role === "assistant" && (message.content || message.files.length > 0 || typing) ? (
                <div className={styles.answer}>
                  {message.content ? <Markdown text={message.content} /> : null}
                  {message.files.length > 0 ? (
                    <div className={styles.messageFiles}>
                      {message.files.map((file) => <GeneratedFileTile key={file.id} file={file} />)}
                    </div>
                  ) : null}
                  {typing}
                </div>
              ) : null}

              {message.role === "user" && message.content ? <p className={styles.userText}>{message.content}</p> : null}
            </article>
          );
        })}
        <div ref={endRef} />
      </div>
    </div>
  );
}
