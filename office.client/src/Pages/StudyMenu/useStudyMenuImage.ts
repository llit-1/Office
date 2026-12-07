import { useEffect, useState } from "react";
import { loadStudyMenuImage, studyMenuImageUrl, type StudyMenuImageSize } from "./studyMenu.api";
import type { StudyMenuItem } from "./studyMenu.types";

type ImageItem = Pick<StudyMenuItem, "id" | "imageVersion" | "isHidden">;

/**
 * Адрес фото позиции для <img>. Обычное фото берётся по ссылке и кэшируется браузером.
 * Фото скрытой позиции видит только редактор: оно грузится с токеном и отдаётся как blob.
 */
export function useStudyMenuImage(item: ImageItem | null, size: StudyMenuImageSize) {
  const needsAuth = Boolean(item?.isHidden && item.imageVersion);
  const publicUrl = item && !needsAuth ? studyMenuImageUrl(item, size) : null;
  const [blobUrl, setBlobUrl] = useState<string | null>(null);

  const itemId = item?.id;
  const imageVersion = item?.imageVersion;

  useEffect(() => {
    setBlobUrl(null);
    if (!needsAuth || itemId === undefined || !imageVersion) return;

    let alive = true;
    let objectUrl: string | null = null;
    loadStudyMenuImage({ id: itemId, imageVersion }, size)
      .then((blob) => {
        if (!alive) return;
        objectUrl = URL.createObjectURL(blob);
        setBlobUrl(objectUrl);
      })
      .catch(() => undefined);

    return () => {
      alive = false;
      if (objectUrl) URL.revokeObjectURL(objectUrl);
    };
  }, [needsAuth, itemId, imageVersion, size]);

  return publicUrl ?? blobUrl;
}
