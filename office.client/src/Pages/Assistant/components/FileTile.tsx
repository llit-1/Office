import CloseRoundedIcon from "@mui/icons-material/CloseRounded";
import { fileKindOf, formatTokens } from "../assistant.utils";
import styles from "../Assistant.module.css";

type FileTileProps = {
  fileName: string;
  /** Сколько символов текста извлечено; пока файл читается, неизвестно. */
  charCount?: number;
  truncated?: boolean;
  uploading?: boolean;
  /** Своя строка под именем вместо описания прочитанного вложения. */
  meta?: string;
  onRemove?: () => void;
};

function describe({ charCount, truncated, uploading, meta }: FileTileProps) {
  if (meta) return meta;
  if (uploading) return "Читается…";
  if (truncated) return "Обрезан: модель видит начало";
  if (charCount !== undefined) return `${formatTokens(charCount)} знаков`;
  return null;
}

/** Плитка файла: метка формата цветом приложения и одна строка о том, что с ним стало. */
export default function FileTile(props: FileTileProps) {
  const { fileName, truncated, uploading, onRemove } = props;
  const { kind, label } = fileKindOf(fileName);
  const description = describe(props);

  return (
    <span className={styles.fileTile} data-uploading={uploading || undefined} title={fileName}>
      <span className={styles.fileBadge} data-kind={kind} aria-hidden="true">{label}</span>
      <span className={styles.fileText}>
        <span className={styles.fileName}>{fileName}</span>
        {description ? <span className={styles.fileMeta} data-warning={truncated || undefined}>{description}</span> : null}
      </span>
      {onRemove ? (
        <button type="button" className={styles.fileRemove} onClick={onRemove} aria-label={`Убрать файл ${fileName}`}>
          <CloseRoundedIcon fontSize="small" />
        </button>
      ) : null}
    </span>
  );
}
