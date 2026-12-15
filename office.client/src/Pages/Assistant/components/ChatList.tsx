import { useState } from "react";
import AddRoundedIcon from "@mui/icons-material/AddRounded";
import DeleteOutlineRoundedIcon from "@mui/icons-material/DeleteOutlineRounded";
import SearchRoundedIcon from "@mui/icons-material/SearchRounded";
import ConfirmModal from "../../../Components/ConfirmModal/ConfirmModal";
import type { AssistantChatListItem } from "../assistant.types";
import { formatChatDate } from "../assistant.utils";
import styles from "../Assistant.module.css";

type ChatListProps = {
  chats: AssistantChatListItem[];
  activeChatId: number | null;
  disabled: boolean;
  onOpen: (chatId: number | null) => void;
  onDelete: (chatId: number) => void;
};

export default function ChatList({ chats, activeChatId, disabled, onOpen, onDelete }: ChatListProps) {
  const [chatToDelete, setChatToDelete] = useState<AssistantChatListItem | null>(null);
  const [query, setQuery] = useState("");

  const normalizedQuery = query.trim().toLowerCase();
  const visibleChats = normalizedQuery
    ? chats.filter((chat) => chat.title.toLowerCase().includes(normalizedQuery))
    : chats;

  return (
    <nav className={styles.chatList} aria-label="Чаты">
      <button type="button" className={styles.newChat} disabled={disabled} onClick={() => onOpen(null)}>
        <AddRoundedIcon fontSize="small" aria-hidden="true" />
        <span>Новый чат</span>
      </button>

      {chats.length > 0 ? (
        <label className={styles.search}>
          <SearchRoundedIcon fontSize="small" aria-hidden="true" />
          <input
            type="search"
            value={query}
            placeholder="Поиск"
            aria-label="Поиск по чатам"
            onChange={(event) => setQuery(event.target.value)}
          />
        </label>
      ) : null}

      <ul className={styles.chatItems}>
        {visibleChats.map((chat) => (
          <li key={chat.id} className={styles.chatItem} data-active={chat.id === activeChatId || undefined}>
            <button
              type="button"
              className={styles.chatOpen}
              disabled={disabled}
              onClick={() => onOpen(chat.id)}
              aria-current={chat.id === activeChatId ? "true" : undefined}
              title={chat.title}
            >
              <span className={styles.chatName}>{chat.title}</span>
              <time className={styles.chatDate} dateTime={chat.updatedAtUtc}>{formatChatDate(chat.updatedAtUtc)}</time>
            </button>
            <button
              type="button"
              className={styles.chatDelete}
              disabled={disabled}
              onClick={() => setChatToDelete(chat)}
              aria-label={`Удалить чат «${chat.title}»`}
            >
              <DeleteOutlineRoundedIcon fontSize="small" />
            </button>
          </li>
        ))}
      </ul>

      {normalizedQuery && visibleChats.length === 0 ? <p className={styles.chatsEmpty}>Ничего не нашлось</p> : null}

      <ConfirmModal
        isOpen={chatToDelete !== null}
        title="Удалить чат?"
        message={chatToDelete ? `«${chatToDelete.title}» удалится вместе с файлами. Потраченный лимит не вернётся.` : ""}
        confirmLabel="Удалить"
        cancelLabel="Отмена"
        onCancel={() => setChatToDelete(null)}
        onConfirm={() => {
          if (chatToDelete) onDelete(chatToDelete.id);
          setChatToDelete(null);
        }}
      />
    </nav>
  );
}
