import { useEffect, useState } from "react";
import Input from "../../../Components/Input/Input";
import LoadingSpinner from "../../../Components/LoadingSpinner/LoadingSpinner";
import Modal from "../../../Components/Modal/Modal";
import StatusBadge from "../../../Components/StatusBadge/StatusBadge";
import { getRequestErrorMessage, getStopLogs } from "../deliveryRequests.api";
import type { RequestLocation, StopLogEntry } from "../deliveryRequests.types";
import styles from "../DeliveryRequests.module.css";

type StopLogsModalProps = {
  location: RequestLocation | null;
  onClose: () => void;
};

const toDateInput = (date: Date) => {
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
};

const matchesQuery = (entry: StopLogEntry, query: string) =>
  [entry.itemName ?? "", String(entry.item), entry.user].some((value) => value.toLocaleLowerCase("ru-RU").includes(query));

// Сервер отдаёт московское время без зоны: new Date читает его как местное, сдвига нет.
const formatMoment = (value: string) =>
  new Date(value).toLocaleString("ru-RU", { day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit" });

const LEVEL_LABELS: Record<number, string> = { 1: "Аудит", 2: "Яндекс" };

function StopLogRow({ entry }: { entry: StopLogEntry }) {
  const created = entry.type === "Create";
  return (
    <li className={styles.stopLogRow}>
      <span className={styles.logTime}>{formatMoment(entry.created)}</span>
      <span className={styles.logTitle}>
        <strong>{entry.itemName ?? `Позиция ${entry.item}`}</strong>
        <span className={styles.stopLogMeta}>
          {formatMoment(entry.begin)} ·{LEVEL_LABELS[entry.permissionLevel] ?? `Уровень ${entry.permissionLevel}`} · {entry.user}
        </span>
      </span>
      <StatusBadge tone={created ? "danger" : "success"}>{created ? "Поставлен" : "Снят"}</StatusBadge>
    </li>
  );
}

/** Журнал постановки и снятия стопов выбранной точки за один день, новые записи сверху. */
export default function StopLogsModal({ location, onClose }: StopLogsModalProps) {
  const [date, setDate] = useState("");
  const [query, setQuery] = useState("");
  const [entries, setEntries] = useState<StopLogEntry[]>([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState("");

  const locationGuid = location?.guid ?? "";
  const today = toDateInput(new Date());
  const normalizedQuery = query.trim().toLocaleLowerCase("ru-RU");
  const visibleEntries = normalizedQuery ? entries.filter((entry) => matchesQuery(entry, normalizedQuery)) : entries;

  // Каждое открытие — с чистого листа: день выбирает пользователь.
  useEffect(() => {
    if (!locationGuid) return;
    setDate("");
    setQuery("");
    setEntries([]);
    setError("");
  }, [locationGuid]);

  useEffect(() => {
    if (!locationGuid || !date) return;
    let cancelled = false;
    setLoading(true);
    setError("");
    // Сервер принимает период; один день — это период с одинаковыми границами.
    getStopLogs(locationGuid, date, date)
      .then((data) => {
        if (!cancelled) setEntries(data);
      })
      .catch((reason: unknown) => {
        if (!cancelled) {
          setEntries([]);
          setError(getRequestErrorMessage(reason, "Не удалось загрузить логи стопов."));
        }
      })
      .finally(() => {
        if (!cancelled) setLoading(false);
      });
    return () => {
      cancelled = true;
    };
  }, [locationGuid, date]);

  return (
    <Modal
      isOpen={location !== null}
      onClose={onClose}
      title={location ? `Логи стопов · ${location.name}` : "Логи стопов"}
      size="lg"
      closeOnBackdropClick
    >
      <div className={styles.modalForm}>
        <div className={styles.inlineField}>
          <Input label="Дата" type="date" value={date} max={today} onChange={(event) => setDate(event.target.value)} />
        </div>

        {!date ? (
          <p className={styles.empty}>Выберите дату.</p>
        ) : loading ? (
          <div className={styles.logLoading}><LoadingSpinner size={36} label="Загружаем логи…" /></div>
        ) : error ? (
          <p className={styles.error} role="alert">{error}</p>
        ) : entries.length === 0 ? (
          <p className={styles.empty}>В этот день стопы на точке не ставили и не снимали.</p>
        ) : (
          <>
            <Input
              label="Поиск"
              type="search"
              placeholder="Позиция или код"
              value={query}
              onChange={(event) => setQuery(event.target.value)}
            />
            {visibleEntries.length === 0 ? (
              <p className={styles.empty}>Ничего не нашлось.</p>
            ) : (
              <ol className={styles.logList} aria-label="Логи стопов">
                {visibleEntries.map((entry) => <StopLogRow key={entry.id} entry={entry} />)}
              </ol>
            )}
          </>
        )}
      </div>
    </Modal>
  );
}
