import { useEffect, useMemo, useState } from "react";
import type { FormEvent } from "react";
import CheckCircleOutlineRoundedIcon from "@mui/icons-material/CheckCircleOutlineRounded";
import DeleteOutlineRoundedIcon from "@mui/icons-material/DeleteOutlineRounded";
import ImageOutlinedIcon from "@mui/icons-material/ImageOutlined";
import RefreshRoundedIcon from "@mui/icons-material/RefreshRounded";
import Button from "../../Components/Button/Button";
import ConfirmModal from "../../Components/ConfirmModal/ConfirmModal";
import Input from "../../Components/Input/Input";
import Modal from "../../Components/Modal/Modal";
import Toggle from "../../Components/Toggle/Toggle";
import { getFriendlyErrorMessage } from "../../Services/api";
import {
  createKnowledgeSection,
  deleteKnowledgeSection,
  knowledgeCoverPath,
  reindexKnowledgeSection,
  testKnowledgePath,
  updateKnowledgeSection,
} from "./knowledgeLibrary.api";
import KnowledgeImage from "./KnowledgeImage";
import type { KnowledgeAdminSection, KnowledgeSectionPayload } from "./knowledgeLibrary.types";
import styles from "./KnowledgeLibrarySectionModal.module.css";

interface EditorState extends KnowledgeSectionPayload { id: string | null; }

interface Props {
  isOpen: boolean;
  section: KnowledgeAdminSection | null;
  onClose: () => void;
  onChanged: (message: string) => Promise<void> | void;
}

const emptyEditor: EditorState = {
  id: null,
  title: "",
  description: "",
  rootPath: "",
  isActive: true,
  sortOrder: 0,
  cover: null,
};

export default function KnowledgeLibrarySectionModal({ isOpen, section, onClose, onChanged }: Props) {
  const [editor, setEditor] = useState<EditorState>({ ...emptyEditor });
  const [saving, setSaving] = useState(false);
  const [testingPath, setTestingPath] = useState(false);
  const [pathResult, setPathResult] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [deleteConfirmationOpen, setDeleteConfirmationOpen] = useState(false);

  useEffect(() => {
    if (!isOpen) return;
    setEditor(section ? {
      id: section.id,
      title: section.title,
      description: section.description,
      rootPath: section.rootPath,
      isActive: section.isActive,
      sortOrder: section.sortOrder,
      cover: null,
    } : { ...emptyEditor });
    setError(null);
    setPathResult(null);
    setDeleteConfirmationOpen(false);
  }, [isOpen, section]);

  const existingCover = section?.hasCover ? knowledgeCoverPath(section.id) : null;
  const localCover = useMemo(() => editor.cover ? URL.createObjectURL(editor.cover) : null, [editor.cover]);
  useEffect(() => () => { if (localCover) URL.revokeObjectURL(localCover); }, [localCover]);

  const close = () => { if (!saving) onClose(); };

  const save = async (event: FormEvent) => {
    event.preventDefault();
    if (!editor.title.trim() || !editor.rootPath.trim()) {
      setError("Заполните название и путь к сетевой папке.");
      return;
    }

    setSaving(true);
    setError(null);
    try {
      if (editor.id) await updateKnowledgeSection(editor.id, editor);
      else await createKnowledgeSection(editor);
      onClose();
      await onChanged(editor.id ? "Раздел обновлён и поставлен на переиндексацию." : "Раздел создан и поставлен на индексацию.");
    } catch (err) {
      setError(getFriendlyErrorMessage(err, "Не удалось сохранить раздел."));
    } finally {
      setSaving(false);
    }
  };

  const testPath = async () => {
    if (!editor.rootPath.trim()) return;
    setTestingPath(true);
    setPathResult(null);
    setError(null);
    try {
      const result = await testKnowledgePath(editor.rootPath);
      setEditor((current) => ({ ...current, rootPath: result.normalizedPath }));
      setPathResult(result.message);
    } catch (err) {
      setError(getFriendlyErrorMessage(err, "Папка недоступна."));
    } finally {
      setTestingPath(false);
    }
  };

  const remove = async () => {
    if (!section) return;
    setDeleteConfirmationOpen(false);
    setSaving(true);
    setError(null);
    try {
      await deleteKnowledgeSection(section.id);
      onClose();
      await onChanged("Раздел удалён. Файлы на сетевом диске не затронуты.");
    } catch (err) {
      setError(getFriendlyErrorMessage(err, "Не удалось удалить раздел."));
    } finally {
      setSaving(false);
    }
  };

  const reindex = async () => {
    if (!section) return;
    setSaving(true);
    setError(null);
    try {
      await reindexKnowledgeSection(section.id);
      await onChanged(`Раздел «${section.title}» поставлен в очередь на переиндексацию.`);
    } catch (err) {
      setError(getFriendlyErrorMessage(err, "Не удалось запустить переиндексацию."));
    } finally {
      setSaving(false);
    }
  };

  return (
    <>
    <Modal
      isOpen={isOpen}
      onClose={() => { if (!deleteConfirmationOpen) close(); }}
      title={section ? "Редактирование раздела" : "Новый раздел"}
      size="md"
      panelClassName={styles.editorPanel}
      bodyClassName={styles.editorBody}
    >
      <form className={styles.form} onSubmit={save}>
        <div className={styles.content}>
          {error && <div className={styles.error}>{error}</div>}
          <div className={styles.identity}>
            <label className={styles.coverPicker} title="Обложка карточки: SVG, PNG, JPG или WEBP до 5 МБ">
              {localCover ? (
                <><img src={localCover} alt="Обложка раздела" /><span className={styles.coverAction}>Заменить</span></>
              ) : existingCover ? (
                <><KnowledgeImage path={existingCover} alt="Обложка раздела" /><span className={styles.coverAction}>Заменить</span></>
              ) : (
                <><ImageOutlinedIcon /><span>Обложка</span></>
              )}
              <input type="file" accept="image/jpeg,image/png,image/webp,image/svg+xml,.svg" onChange={(e) => setEditor({ ...editor, cover: e.target.files?.[0] ?? null })} />
            </label>
            <div className={styles.fields}>
              <Input label="Название раздела" maxLength={160} value={editor.title} onChange={(e) => setEditor({ ...editor, title: e.target.value })} />
              <Input label="Короткое описание" maxLength={500} value={editor.description} onChange={(e) => setEditor({ ...editor, description: e.target.value })} />
            </div>
          </div>

          <div className={styles.pathBlock}>
            <div className={styles.pathInput}>
              <Input label="Путь к сетевой папке" value={editor.rootPath} placeholder="\\server\share\folder" onChange={(e) => { setEditor({ ...editor, rootPath: e.target.value }); setPathResult(null); }} />
              <Button variant="secondary" onClick={() => void testPath()} loading={testingPath}>Проверить путь</Button>
            </div>
            {pathResult && <span className={styles.pathSuccess}><CheckCircleOutlineRoundedIcon /> {pathResult}</span>}
          </div>

          <Toggle
            checked={editor.isActive}
            onChange={(checked) => setEditor({ ...editor, isActive: checked })}
            label="Раздел активен"
            containerClassName={styles.activeToggle}
          />
        </div>

        <footer className={styles.footer}>
          <div className={styles.footerGroup}>
            {section && <Button variant="danger" leadingIcon={<DeleteOutlineRoundedIcon />} onClick={() => setDeleteConfirmationOpen(true)} disabled={saving}>Удалить</Button>}
            {section && <Button variant="ghost" leadingIcon={<RefreshRoundedIcon />} onClick={() => void reindex()} disabled={saving} title="Повторно прочитать файлы с диска">Обновить индекс</Button>}
          </div>
          <div className={styles.footerGroup}>
            <Button variant="secondary" onClick={close} disabled={saving}>Отмена</Button>
            <Button variant="primary" type="submit" loading={saving}>Сохранить</Button>
          </div>
        </footer>
      </form>
    </Modal>
    <ConfirmModal
      isOpen={deleteConfirmationOpen}
      title="Удалить раздел?"
      message={`Раздел «${section?.title ?? ""}» исчезнет из библиотеки. Файлы на сетевом диске останутся без изменений.`}
      confirmLabel="Удалить"
      cancelLabel="Отмена"
      onCancel={() => setDeleteConfirmationOpen(false)}
      onConfirm={() => void remove()}
      panelClassName={styles.confirmPanel}
    />
    </>
  );
}
