import { useState, type FormEvent } from "react";
import AddRoundedIcon from "@mui/icons-material/AddRounded";
import ArrowDownwardRoundedIcon from "@mui/icons-material/ArrowDownwardRounded";
import ArrowUpwardRoundedIcon from "@mui/icons-material/ArrowUpwardRounded";
import CheckRoundedIcon from "@mui/icons-material/CheckRounded";
import DeleteOutlineRoundedIcon from "@mui/icons-material/DeleteOutlineRounded";
import EditRoundedIcon from "@mui/icons-material/EditRounded";
import ConfirmModal from "../../../Components/ConfirmModal/ConfirmModal";
import Input from "../../../Components/Input/Input";
import Modal from "../../../Components/Modal/Modal";
import { getFriendlyErrorMessage } from "../../../Services/api";
import {
  createStudyMenuCategory,
  deleteStudyMenuCategory,
  renameStudyMenuCategory,
  reorderStudyMenuCategories,
} from "../studyMenu.api";
import type { StudyMenuCategory } from "../studyMenu.types";
import { getSubcategories, getTopCategories, moveById } from "../studyMenu.utils";
import styles from "../StudyMenuEditor.module.css";

type CategoriesModalProps = {
  isOpen: boolean;
  categories: StudyMenuCategory[];
  onClose: () => void;
  onChanged: (categories: StudyMenuCategory[]) => void;
  /** Удаление категории снимает её с позиций, поэтому меню перечитывается целиком. */
  onDeleted: () => void;
};

export default function CategoriesModal({ isOpen, categories, onClose, onChanged, onDeleted }: CategoriesModalProps) {
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [editing, setEditing] = useState<{ id: number; title: string } | null>(null);
  const [deleting, setDeleting] = useState<StudyMenuCategory | null>(null);

  const run = async (action: () => Promise<void>) => {
    setBusy(true);
    setError(null);
    try {
      await action();
      return true;
    } catch (actionError) {
      setError(getFriendlyErrorMessage(actionError, "Не удалось сохранить категории."));
      return false;
    } finally {
      setBusy(false);
    }
  };

  const addCategory = (title: string, parentId: number | null) =>
    run(async () => {
      const created = await createStudyMenuCategory(title, parentId);
      onChanged([...categories, created]);
    });

  const saveRename = () => {
    if (!editing) return;
    const { id, title } = editing;
    void run(async () => {
      const renamed = await renameStudyMenuCategory(id, title);
      onChanged(categories.map((category) => (category.id === id ? renamed : category)));
      setEditing(null);
    });
  };

  const move = (category: StudyMenuCategory, offset: -1 | 1) => {
    const siblings = categories.filter((candidate) => candidate.parentId === category.parentId);
    const reordered = moveById(siblings, category.id, offset);
    void run(async () => {
      await reorderStudyMenuCategories(category.parentId, reordered.map((sibling) => sibling.id));
      const others = categories.filter((candidate) => candidate.parentId !== category.parentId);
      onChanged([...others, ...reordered]);
    });
  };

  const confirmDelete = () => {
    if (!deleting) return;
    const categoryId = deleting.id;
    setDeleting(null);
    void run(async () => {
      await deleteStudyMenuCategory(categoryId);
      onDeleted();
    });
  };

  const renderRow = (category: StudyMenuCategory, index: number, siblingsCount: number) => (
    <div className={styles.categoryRow} data-level={category.parentId === null ? "top" : "sub"}>
      {editing?.id === category.id ? (
        <form
          className={styles.categoryRename}
          onSubmit={(event) => {
            event.preventDefault();
            saveRename();
          }}
        >
          <Input
            label="Название категории"
            labelVisible={false}
           
            maxLength={100}
            value={editing.title}
            onChange={(event) => setEditing({ id: category.id, title: event.target.value })}
            onKeyDown={(event) => {
              if (event.key === "Escape") {
                event.stopPropagation();
                setEditing(null);
              }
            }}
          />
          <button type="submit" className={styles.iconButton} aria-label="Сохранить название" disabled={busy}>
            <CheckRoundedIcon />
          </button>
        </form>
      ) : (
        <>
          <span className={styles.categoryTitle}>{category.title}</span>
          <div className={styles.rowActions}>
            <button type="button" className={styles.iconButton} aria-label="Выше" disabled={busy || index === 0} onClick={() => move(category, -1)}>
              <ArrowUpwardRoundedIcon />
            </button>
            <button type="button" className={styles.iconButton} aria-label="Ниже" disabled={busy || index === siblingsCount - 1} onClick={() => move(category, 1)}>
              <ArrowDownwardRoundedIcon />
            </button>
            <button type="button" className={styles.iconButton} aria-label="Переименовать" disabled={busy} onClick={() => setEditing({ id: category.id, title: category.title })}>
              <EditRoundedIcon />
            </button>
            <button type="button" className={styles.iconButton} aria-label="Удалить" disabled={busy} onClick={() => setDeleting(category)}>
              <DeleteOutlineRoundedIcon />
            </button>
          </div>
        </>
      )}
    </div>
  );

  const topCategories = getTopCategories(categories);

  return (
    <>
      <Modal isOpen={isOpen} onClose={onClose} title="Категории" size="md" bodyClassName={styles.modalBody}>
        <div className={styles.categoriesList}>
          {topCategories.map((category, index) => {
            const subcategories = getSubcategories(categories, category.id);
            return (
              <section key={category.id} className={styles.categoryGroup}>
                {renderRow(category, index, topCategories.length)}
                {subcategories.map((subcategory, subIndex) => (
                  <div key={subcategory.id}>{renderRow(subcategory, subIndex, subcategories.length)}</div>
                ))}
                <AddCategoryForm label="Новая подкатегория" disabled={busy} isSub onAdd={(title) => addCategory(title, category.id)} />
              </section>
            );
          })}
          <AddCategoryForm label="Новая категория" disabled={busy} onAdd={(title) => addCategory(title, null)} />
        </div>
        {error ? <p className={styles.formError} role="alert">{error}</p> : null}
      </Modal>

      <ConfirmModal
        isOpen={deleting !== null}
        title="Удалить категорию?"
        message={deleting ? `«${deleting.title}» и её подкатегории пропадут из меню. Позиции останутся.` : ""}
        confirmLabel="Удалить"
        cancelLabel="Отмена"
        onCancel={() => setDeleting(null)}
        onConfirm={confirmDelete}
      />
    </>
  );
}

type AddCategoryFormProps = {
  label: string;
  disabled: boolean;
  isSub?: boolean;
  onAdd: (title: string) => Promise<boolean>;
};

function AddCategoryForm({ label, disabled, isSub, onAdd }: AddCategoryFormProps) {
  const [title, setTitle] = useState("");

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    const trimmed = title.trim();
    if (!trimmed) return;
    if (await onAdd(trimmed)) setTitle("");
  };

  return (
    <form className={styles.addCategory} data-level={isSub ? "sub" : "top"} onSubmit={(event) => void submit(event)}>
      <Input label={label} labelVisible={false} placeholder={label} maxLength={100} value={title} onChange={(event) => setTitle(event.target.value)} />
      <button type="submit" className={styles.iconButton} aria-label={label} disabled={disabled || !title.trim()}>
        <AddRoundedIcon />
      </button>
    </form>
  );
}
