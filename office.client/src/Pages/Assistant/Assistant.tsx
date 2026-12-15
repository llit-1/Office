import { useEffect, useMemo, useRef, useState, type DragEvent } from "react";
import MenuRoundedIcon from "@mui/icons-material/MenuRounded";
import TuneRoundedIcon from "@mui/icons-material/TuneRounded";
import { useDispatch, useSelector } from "react-redux";
import { Link } from "react-router-dom";
import { hasRequiredRole } from "../../App/access";
import type { RootState } from "../../Store";
import { pathSet, visibleSet } from "../../Store/stateForBackButtonSlice";
import { titleSet } from "../../Store/stateForPageTitleSlice";
import { ASSISTANT_ADMIN_ROLE } from "./assistantRoles";
import { formatTokens, remainingTokens } from "./assistant.utils";
import ChatList from "./components/ChatList";
import Composer, { type ComposerPrefill } from "./components/Composer";
import MessageList from "./components/MessageList";
import ModeSelect from "./components/ModeSelect";
import { useAssistantChat } from "./useAssistantChat";
import styles from "./Assistant.module.css";

const USAGE_WARNING_SHARE = 0.9;
const KNOWLEDGE_LIBRARY_ROLES = ["KnowledgeLibrary_*", "KnowledgeLibraryAdmin"];
const ORDER_ROLES = ["OrdersTTAdmin", "Order_man", "Order_woman", "Order_view"];
const FRANCHISEE_REPORT_ROLES = ["ReportsFranchisee"];

function hasFiles(event: DragEvent) {
  return Array.from(event.dataTransfer.types).includes("Files");
}

/** Чат с ИИ-ассистентом: слева узкая панель диалогов, справа переписка. Файлы можно бросить прямо в окно. */
export default function Assistant() {
  const dispatch = useDispatch();
  const roles = useSelector((state: RootState) => state.userData.roles);
  const isAdmin = hasRequiredRole(roles, ASSISTANT_ADMIN_ROLE);
  const sections = useMemo(
    () => ({
      library: hasRequiredRole(roles, KNOWLEDGE_LIBRARY_ROLES),
      orders: hasRequiredRole(roles, ORDER_ROLES),
      reports: hasRequiredRole(roles, FRANCHISEE_REPORT_ROLES),
    }),
    [roles],
  );
  const [prefill, setPrefill] = useState<ComposerPrefill | null>(null);
  const chat = useAssistantChat();
  const [chatsOpen, setChatsOpen] = useState(false);
  const [dragging, setDragging] = useState(false);
  const dragDepthRef = useRef(0);

  const limitReached = chat.usage !== null && chat.usage.used >= chat.usage.limit;
  const usedShare = chat.usage && chat.usage.limit > 0 ? Math.min(1, chat.usage.used / chat.usage.limit) : 0;
  const activeTitle = chat.chats.find((item) => item.id === chat.activeChatId)?.title ?? "Новый чат";
  const canDrop = !chat.sending && !limitReached;

  useEffect(() => {
    dispatch(pathSet({ path: "/Main" }));
    dispatch(visibleSet({ visible: true }));
    dispatch(titleSet({ title: "ИИ-ассистент" }));
  }, [dispatch]);

  const openChat = (chatId: number | null) => {
    setChatsOpen(false);
    void chat.openChat(chatId);
  };

  const handleDragEnter = (event: DragEvent) => {
    if (!canDrop || !hasFiles(event)) return;
    event.preventDefault();
    dragDepthRef.current += 1;
    setDragging(true);
  };

  const handleDragLeave = () => {
    dragDepthRef.current = Math.max(0, dragDepthRef.current - 1);
    if (dragDepthRef.current === 0) setDragging(false);
  };

  const handleDrop = (event: DragEvent) => {
    event.preventDefault();
    dragDepthRef.current = 0;
    setDragging(false);
    if (canDrop) chat.addFiles(Array.from(event.dataTransfer.files));
  };

  return (
    <div className={styles.page}>
      <aside className={styles.sidebar} data-open={chatsOpen || undefined}>
        <ChatList
          chats={chat.chats}
          activeChatId={chat.activeChatId}
          disabled={chat.sending}
          onOpen={openChat}
          onDelete={(chatId) => void chat.removeChat(chatId)}
        />
      </aside>
      {chatsOpen ? <div className={styles.backdrop} onClick={() => setChatsOpen(false)} aria-hidden="true" /> : null}

      <section
        className={styles.main}
        data-dragging={dragging || undefined}
        onDragEnter={handleDragEnter}
        onDragOver={(event) => { if (canDrop && hasFiles(event)) event.preventDefault(); }}
        onDragLeave={handleDragLeave}
        onDrop={handleDrop}
      >
        <header className={styles.header}>
          <button
            type="button"
            className={`${styles.iconButton} ${styles.chatsToggle}`}
            onClick={() => setChatsOpen((open) => !open)}
            aria-label="Чаты"
            aria-expanded={chatsOpen}
          >
            <MenuRoundedIcon />
          </button>

          <h2 className={styles.chatTitle} title={activeTitle}>{activeTitle}</h2>

          <ModeSelect modes={chat.modes} value={chat.mode} disabled={chat.sending} onChange={chat.setMode} />

          {chat.usage ? (
            <div
              className={styles.usage}
              data-warning={usedShare >= USAGE_WARNING_SHARE || undefined}
              title={`Израсходовано ${formatTokens(chat.usage.used)} из ${formatTokens(chat.usage.limit)} токенов`}
            >
              <span className={styles.usageText}>
                {`Осталось ${formatTokens(remainingTokens(chat.usage))}`}
                <span className={styles.usageLimit}>{` из ${formatTokens(chat.usage.limit)}`}</span>
              </span>
              <span className={styles.usageTrack} aria-hidden="true">
                <span className={styles.usageFill} style={{ width: `${(1 - usedShare) * 100}%` }} />
              </span>
            </div>
          ) : null}

          {isAdmin ? (
            <Link to="/Assistant/Limits" className={styles.iconButton} aria-label="Лимиты пользователей" title="Лимиты пользователей">
              <TuneRoundedIcon />
            </Link>
          ) : null}
        </header>

        <MessageList
          messages={chat.messages}
          loading={chat.chatLoading}
          sending={chat.sending}
          status={chat.status}
          sections={sections}
          onExample={(text) => setPrefill((current) => ({ id: (current?.id ?? 0) + 1, text }))}
        />

        <Composer
          prefill={prefill}
          files={chat.files}
          sending={chat.sending}
          limitReached={limitReached}
          onAddFiles={chat.addFiles}
          onRemoveFile={chat.removeFile}
          onSend={chat.send}
          onStop={chat.stop}
        />

        {dragging ? (
          <div className={styles.dropZone} aria-hidden="true">
            <span>Отпустите, чтобы прикрепить</span>
          </div>
        ) : null}
      </section>
    </div>
  );
}
