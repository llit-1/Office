import { useEffect, useMemo, useRef, useState } from "react";
import { Controller, useFieldArray, useForm } from "react-hook-form";
import AddPhotoAlternateRoundedIcon from "@mui/icons-material/AddPhotoAlternateRounded";
import AddRoundedIcon from "@mui/icons-material/AddRounded";
import DeleteOutlineRoundedIcon from "@mui/icons-material/DeleteOutlineRounded";
import Button from "../../../Components/Button/Button";
import Input from "../../../Components/Input/Input";
import Modal from "../../../Components/Modal/Modal";
import { Toggle } from "../../../Components/Toggle/Toggle";
import { getFriendlyErrorMessage } from "../../../Services/api";
import {
  createStudyMenuItem,
  deleteStudyMenuImage,
  updateStudyMenuItem,
  uploadStudyMenuImage,
} from "../studyMenu.api";
import type { StudyMenuCategory, StudyMenuItem, StudyMenuItemForm } from "../studyMenu.types";
import { FULL_IMAGE_SIDE, getSubcategories, getTopCategories, shrinkImage, THUMBNAIL_IMAGE_SIDE } from "../studyMenu.utils";
import { useStudyMenuImage } from "../useStudyMenuImage";
import CategoryPicker from "./CategoryPicker";
import CompositionField from "./CompositionField";
import styles from "../StudyMenuEditor.module.css";

const COMPOSITION_MAX_LENGTH = 4000;
const CHARACTERISTICS_MAX_COUNT = 20;

type PhotoChange =
  | { kind: "keep" }
  | { kind: "replace"; blob: Blob; thumbnail: Blob; previewUrl: string }
  | { kind: "remove" };

type ItemEditorModalProps = {
  isOpen: boolean;
  item: StudyMenuItem | null;
  categories: readonly StudyMenuCategory[];
  marks: readonly string[];
  onClose: () => void;
  onSaved: (item: StudyMenuItem) => void;
  onDelete: (item: StudyMenuItem) => void;
};

function toFormValues(item: StudyMenuItem | null): StudyMenuItemForm {
  return {
    title: item?.title ?? "",
    composition: item?.composition ?? "",
    mark: item?.mark ?? "",
    characteristics: item?.characteristics.map((entry) => ({ ...entry })) ?? [],
    categoryIds: item?.categoryIds ?? [],
    isHidden: item?.isHidden ?? false,
  };
}

export default function ItemEditorModal({ isOpen, item, categories, marks, onClose, onSaved, onDelete }: ItemEditorModalProps) {
  const fileInputRef = useRef<HTMLInputElement | null>(null);
  const [photo, setPhoto] = useState<PhotoChange>({ kind: "keep" });
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);

  const { control, register, handleSubmit, reset, formState } = useForm<StudyMenuItemForm>({
    defaultValues: toFormValues(item),
  });
  const characteristics = useFieldArray({ control, name: "characteristics" });

  useEffect(() => {
    if (!isOpen) return;
    reset(toFormValues(item));
    setPhoto({ kind: "keep" });
    setError(null);
  }, [isOpen, item, reset]);

  useEffect(() => () => {
    if (photo.kind === "replace") URL.revokeObjectURL(photo.previewUrl);
  }, [photo]);

  const groups = useMemo(
    () => getTopCategories(categories).map((category) => ({ category, subcategories: getSubcategories(categories, category.id) })),
    [categories],
  );
  const currentImageUrl = useStudyMenuImage(item, "full");
  const previewUrl = photo.kind === "replace" ? photo.previewUrl : photo.kind === "remove" ? null : currentImageUrl;
  const isChanged = formState.isDirty || photo.kind !== "keep";

  const handlePhotoSelected = async (file: File | undefined) => {
    if (!file) return;
    try {
      const blob = await shrinkImage(file, FULL_IMAGE_SIDE);
      const thumbnail = await shrinkImage(blob, THUMBNAIL_IMAGE_SIDE);
      setPhoto({ kind: "replace", blob, thumbnail, previewUrl: URL.createObjectURL(blob) });
      setError(null);
    } catch (shrinkError) {
      setError(shrinkError instanceof Error ? shrinkError.message : "Не удалось обработать фото.");
    } finally {
      if (fileInputRef.current) fileInputRef.current.value = "";
    }
  };

  const submit = handleSubmit(async (values) => {
    setSaving(true);
    setError(null);
    try {
      let saved = item ? await updateStudyMenuItem(item.id, values) : await createStudyMenuItem(values);
      if (photo.kind === "replace") saved = await uploadStudyMenuImage(saved.id, photo.blob, photo.thumbnail);
      if (photo.kind === "remove" && item?.imageVersion) saved = await deleteStudyMenuImage(saved.id);
      onSaved(saved);
    } catch (saveError) {
      setError(getFriendlyErrorMessage(saveError, "Не удалось сохранить позицию."));
    } finally {
      setSaving(false);
    }
  });

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      title={item ? "Позиция меню" : "Новая позиция"}
      size="lg"
      bodyClassName={styles.modalBody}
    >
      <form className={styles.itemForm} onSubmit={(event) => void submit(event)} noValidate>
        <div className={styles.itemTop}>
          <div className={styles.photoColumn}>
            <button type="button" className={styles.photoPicker} onClick={() => fileInputRef.current?.click()}>
              {previewUrl ? (
                <>
                  <img src={previewUrl} alt="" />
                  <span className={styles.photoOverlay}>Заменить фото</span>
                </>
              ) : (
                <span className={styles.photoPlaceholder}>
                  <AddPhotoAlternateRoundedIcon />
                  <span>Добавить фото</span>
                </span>
              )}
            </button>
            <input
              ref={fileInputRef}
              type="file"
              accept="image/jpeg,image/png,image/webp"
              hidden
              onChange={(event) => void handlePhotoSelected(event.target.files?.[0])}
            />
            {previewUrl ? (
              <Button variant="ghost" size="sm" onClick={() => setPhoto({ kind: "remove" })}>
                Убрать фото
              </Button>
            ) : null}
          </div>

          <div className={styles.fieldsColumn}>
            <div className={styles.field}>
              <Input
                label="Название"
                maxLength={200}
                aria-invalid={formState.errors.title ? true : undefined}
                {...register("title", { validate: (value) => value.trim().length > 0 || "Укажите название." })}
              />
              {formState.errors.title ? (
                <p className={styles.fieldError} role="alert">{formState.errors.title.message}</p>
              ) : null}
            </div>

            <div className={styles.field}>
              <Input label="Метка на фото" maxLength={60} list="study-menu-marks" placeholder="Например, «Без сахара»" {...register("mark")} />
              <datalist id="study-menu-marks">
                {marks.map((mark) => <option key={mark} value={mark} />)}
              </datalist>
            </div>

            <Controller
              control={control}
              name="isHidden"
              render={({ field }) => (
                <div className={styles.visibilityRow}>
                  <div>
                    <strong>Показывать в меню</strong>
                    <small>Скрытую позицию видит только редактор.</small>
                  </div>
                  <Toggle checked={!field.value} onChange={(visible) => field.onChange(!visible)} ariaLabel="Показывать в меню" />
                </div>
              )}
            />
          </div>
        </div>

        <Controller
          control={control}
          name="composition"
          render={({ field }) => (
            <CompositionField
              ref={field.ref}
              value={field.value}
              maxLength={COMPOSITION_MAX_LENGTH}
              onChange={field.onChange}
              onBlur={field.onBlur}
            />
          )}
        />

        <section className={styles.formSection} aria-labelledby="study-menu-characteristics">
          <div className={styles.sectionHeader}>
            <div>
              <h3 id="study-menu-characteristics" className={styles.sectionTitle}>Характеристики</h3>
              <p className={styles.sectionHint}>Короткие пары «название — значение» под составом, например «Мука — ржаная».</p>
            </div>
            {characteristics.fields.length < CHARACTERISTICS_MAX_COUNT ? (
              <Button variant="secondary" size="sm" leadingIcon={<AddRoundedIcon />} onClick={() => characteristics.append({ title: "", value: "" })}>
                Добавить
              </Button>
            ) : null}
          </div>
          {characteristics.fields.map((field, index) => (
            <div key={field.id} className={styles.characteristicRow}>
              <Input label="Название" placeholder="Мука" maxLength={60} {...register(`characteristics.${index}.title`)} />
              <Input label="Значение" placeholder="Ржаная" maxLength={200} {...register(`characteristics.${index}.value`)} />
              <button
                type="button"
                className={styles.iconButton}
                aria-label="Удалить характеристику"
                onClick={() => characteristics.remove(index)}
              >
                <DeleteOutlineRoundedIcon />
              </button>
            </div>
          ))}
        </section>

        <section className={styles.formSection} aria-labelledby="study-menu-categories">
          <div className={styles.sectionHeader}>
            <div>
              <h3 id="study-menu-categories" className={styles.sectionTitle}>Категории</h3>
              <p className={styles.sectionHint}>Позиция с подкатегорией видна и во всей категории.</p>
            </div>
          </div>
          <Controller
            control={control}
            name="categoryIds"
            render={({ field }) => <CategoryPicker groups={groups} value={field.value} onChange={field.onChange} />}
          />
        </section>

        {error ? <p className={styles.formError} role="alert">{error}</p> : null}

        <div className={styles.modalActions}>
          {item ? (
            <Button variant="ghost" className={styles.deleteButton} leadingIcon={<DeleteOutlineRoundedIcon />} disabled={saving} onClick={() => onDelete(item)}>
              Удалить
            </Button>
          ) : null}
          <Button variant="secondary" onClick={onClose} disabled={saving}>
            Отмена
          </Button>
          <Button variant="primary" type="submit" loading={saving} disabled={!isChanged}>
            Сохранить
          </Button>
        </div>
      </form>
    </Modal>
  );
}
