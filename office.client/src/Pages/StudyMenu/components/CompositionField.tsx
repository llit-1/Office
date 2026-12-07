import { forwardRef, useImperativeHandle, useRef, type ChangeEvent } from "react";
import FormatBoldRoundedIcon from "@mui/icons-material/FormatBoldRounded";
import FormatColorTextRoundedIcon from "@mui/icons-material/FormatColorTextRounded";
import Textarea from "../../../Components/Textarea/Textarea";
import styles from "../StudyMenuEditor.module.css";

type CompositionFieldProps = {
  value: string;
  maxLength: number;
  onChange: (value: string) => void;
  onBlur: () => void;
};

/** Текст состава с кнопками «жирный» и «выделение»: они оборачивают выделенный кусок в ** или ==. */
const CompositionField = forwardRef<HTMLTextAreaElement, CompositionFieldProps>(
  ({ value, maxLength, onChange, onBlur }, forwardedRef) => {
    const textareaRef = useRef<HTMLTextAreaElement | null>(null);
    useImperativeHandle(forwardedRef, () => textareaRef.current as HTMLTextAreaElement);

    const wrapSelection = (marker: string) => {
      const textarea = textareaRef.current;
      if (!textarea) return;

      const { selectionStart, selectionEnd } = textarea;
      const selected = value.slice(selectionStart, selectionEnd);
      const next = `${value.slice(0, selectionStart)}${marker}${selected}${marker}${value.slice(selectionEnd)}`;
      onChange(next);

      requestAnimationFrame(() => {
        textarea.focus();
        textarea.setSelectionRange(selectionStart + marker.length, selectionEnd + marker.length);
      });
    };

    return (
      <section className={styles.formSection} aria-labelledby="study-menu-composition">
        <div className={styles.sectionHeader}>
          <div>
            <h3 id="study-menu-composition" className={styles.sectionTitle}>Состав и описание</h3>
            <p className={styles.sectionHint}>Выделите текст и нажмите кнопку справа.</p>
          </div>
          <div className={styles.formatBar}>
            <button type="button" className={styles.formatButton} aria-label="Жирный" title="Жирный" onClick={() => wrapSelection("**")}>
              <FormatBoldRoundedIcon />
            </button>
            <button type="button" className={styles.formatButton} aria-label="Выделить цветом" title="Выделить цветом" onClick={() => wrapSelection("==")}>
              <FormatColorTextRoundedIcon />
            </button>
          </div>
        </div>
        <Textarea
          ref={textareaRef}
          label="Состав и описание"
          labelVisible={false}
          rows={9}
          maxLength={maxLength}
          value={value}
          onBlur={onBlur}
          onChange={(event: ChangeEvent<HTMLTextAreaElement>) => onChange(event.target.value)}
        />
      </section>
    );
  },
);

CompositionField.displayName = "CompositionField";

export default CompositionField;
