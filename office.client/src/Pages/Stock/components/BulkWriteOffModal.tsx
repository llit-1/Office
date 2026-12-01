import { useEffect, useId, useMemo, useState, type FormEvent } from "react";
import CloseRoundedIcon from "@mui/icons-material/CloseRounded";
import DeleteOutlineRoundedIcon from "@mui/icons-material/DeleteOutlineRounded";
import Button from "../../../Components/Button/Button";
import Modal from "../../../Components/Modal/Modal";
import Textarea from "../../../Components/Textarea/Textarea";
import { getStockErrorMessage, writeOffStockObjects } from "../stock.api";
import type { StockBulkWriteOffResult, StockSearchItem } from "../stock.types";
import { formatObjectCode, objectsLabel } from "../stock.utils";
import shared from "../StockShared.module.css";
import modalStyles from "./StockModals.module.css";
import styles from "./BulkWriteOffModal.module.css";

type BulkWriteOffModalProps = {
  isOpen: boolean;
  items: StockSearchItem[];
  onClose: () => void;
  onRemove: (code: string) => void;
  /** Вызывается после ответа сервера; модалка остаётся открытой, если часть объектов не списалась. */
  onResult: (result: StockBulkWriteOffResult) => void;
};

type ItemGroup = {
  key: string;
  title: string;
  path: string;
  items: StockSearchItem[];
};

const itemTitle = (item: StockSearchItem) => item.name ?? item.subCategory ?? item.category ?? "Без категории";

function groupItems(items: StockSearchItem[]): ItemGroup[] {
  const groups = new Map<string, ItemGroup>();
  for (const item of items) {
    const path = [item.category, item.subCategory].filter(Boolean).join(" / ");
    const key = `${path}|${itemTitle(item)}`;
    const group = groups.get(key) ?? { key, title: itemTitle(item), path, items: [] };
    group.items.push(item);
    groups.set(key, group);
  }

  return [...groups.values()];
}

export default function BulkWriteOffModal({ isOpen, items, onClose, onRemove, onResult }: BulkWriteOffModalProps) {
  const errorId = useId();
  const [comment, setComment] = useState("");
  const [submitted, setSubmitted] = useState(false);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  const [failures, setFailures] = useState<Record<string, string>>({});

  useEffect(() => {
    if (!isOpen) return;
    setComment("");
    setSubmitted(false);
    setError("");
    setFailures({});
  }, [isOpen]);

  const groups = useMemo(() => groupItems(items), [items]);
  const failedItems = items.filter((item) => failures[item.code]);

  const commentError = comment.trim().length >= 2 ? "" : "Укажите причину списания, хотя бы 2 символа.";
  const showCommentError = submitted && Boolean(commentError);

  const handleSubmit = async (event: FormEvent) => {
    event.preventDefault();
    setSubmitted(true);
    if (items.length === 0 || commentError || saving) return;

    setSaving(true);
    setError("");
    try {
      const result = await writeOffStockObjects(items.map((item) => item.code), comment.trim());
      setFailures(Object.fromEntries(result.failed.map((failure) => [failure.code, failure.message])));
      onResult(result);
    } catch (reason) {
      setError(getStockErrorMessage(reason, "Не удалось списать объекты. Попробуйте ещё раз."));
    } finally {
      setSaving(false);
    }
  };

  return (
    <Modal
      isOpen={isOpen && items.length > 0}
      onClose={saving ? () => undefined : onClose}
      title={`Списание: ${objectsLabel(items.length)}`}
      size="md"
    >
      <form className={modalStyles.form} onSubmit={handleSubmit} noValidate>
        {failedItems.length > 0 ? (
          <div className={styles.failures} role="alert">
            <p className={styles.failuresTitle}>Не списались: {objectsLabel(failedItems.length)}. Остальные списаны.</p>
            <ul className={styles.failureList}>
              {failedItems.map((item) => (
                <li key={item.code}>
                  <span className={shared.code}>{formatObjectCode(item.code)}</span>
                  <span>{failures[item.code]}</span>
                </li>
              ))}
            </ul>
          </div>
        ) : (
          <p className={modalStyles.dangerNote}>
            Объекты получат статус «Списан» и пропадут из поиска активных. Отменить списание в портале нельзя.
          </p>
        )}

        <div className={styles.groups}>
          {groups.map((group) => (
            <section key={group.key} className={styles.group} aria-label={group.title}>
              <header className={styles.groupHeader}>
                <span className={styles.groupTitle}>{group.title}</span>
                {group.path ? <span className={shared.muted}>{group.path}</span> : null}
                <span className={styles.groupCount}>{group.items.length}</span>
              </header>
              <ul className={styles.chips}>
                {group.items.map((item) => (
                  <li key={item.code} className={styles.chip} data-failed={failures[item.code] ? "true" : undefined} title={formatObjectCode(item.code)}>
                    <span className={shared.code}>…{item.code.slice(-4)}</span>
                    <button
                      type="button"
                      className={styles.chipRemove}
                      onClick={() => onRemove(item.code)}
                      disabled={saving}
                      aria-label={`Убрать ${formatObjectCode(item.code)} из списания`}
                    >
                      <CloseRoundedIcon />
                    </button>
                  </li>
                ))}
              </ul>
            </section>
          ))}
        </div>

        <div className={`${shared.field} ${showCommentError ? shared.invalid : ""}`}>
          <Textarea
            label="Причина списания *"
            value={comment}
            onChange={(event) => setComment(event.target.value)}
            maxLength={1000}
            placeholder="Например: сломан ФН, ремонт нецелесообразен"
            aria-required
            aria-invalid={showCommentError || undefined}
            aria-describedby={showCommentError ? errorId : undefined}
          />
          {showCommentError ? <p id={errorId} className={shared.fieldError}>{commentError}</p> : null}
        </div>

        {error ? <p className={modalStyles.formError} role="alert">{error}</p> : null}

        <div className={modalStyles.actions}>
          <Button variant="secondary" onClick={onClose} disabled={saving}>Отмена</Button>
          <Button type="submit" variant="danger" loading={saving} leadingIcon={<DeleteOutlineRoundedIcon />}>
            Списать {items.length}
          </Button>
        </div>
      </form>
    </Modal>
  );
}
