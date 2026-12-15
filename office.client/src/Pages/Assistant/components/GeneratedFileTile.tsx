import { useState } from "react";
import { useNotifications } from "@toolpad/core";
import { getFriendlyErrorMessage } from "../../../Services/api";
import { downloadAssistantFile } from "../assistant.api";
import type { AssistantGeneratedFile } from "../assistant.types";
import { formatFileSize } from "../assistant.utils";
import FileTile from "./FileTile";
import styles from "../Assistant.module.css";

/** Файл из ответа ассистента: по клику скачивается запросом с токеном в заголовке и сохраняется из blob. */
export default function GeneratedFileTile({ file }: { file: AssistantGeneratedFile }) {
  const notifications = useNotifications();
  const [loading, setLoading] = useState(false);

  const handleDownload = async () => {
    setLoading(true);
    try {
      const blob = await downloadAssistantFile(file.id);
      const url = URL.createObjectURL(blob);
      const link = document.createElement("a");
      link.href = url;
      link.download = file.fileName;
      link.click();
      URL.revokeObjectURL(url);
    } catch (error: unknown) {
      notifications.show(getFriendlyErrorMessage(error, "Не удалось скачать файл."), { severity: "error", autoHideDuration: 6000 });
    } finally {
      setLoading(false);
    }
  };

  return (
    <button
      type="button"
      className={styles.fileDownload}
      onClick={handleDownload}
      disabled={loading}
      aria-label={`Скачать ${file.fileName}`}
    >
      <FileTile fileName={file.fileName} uploading={loading} meta={`Скачать · ${formatFileSize(file.sizeBytes)}`} />
    </button>
  );
}
