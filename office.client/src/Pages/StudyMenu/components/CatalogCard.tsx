import { memo } from "react";
import ArrowBackRoundedIcon from "@mui/icons-material/ArrowBackRounded";
import ArrowForwardRoundedIcon from "@mui/icons-material/ArrowForwardRounded";
import RestaurantMenuRoundedIcon from "@mui/icons-material/RestaurantMenuRounded";
import type { StudyMenuItem } from "../studyMenu.types";
import { useStudyMenuImage } from "../useStudyMenuImage";
import styles from "../StudyMenu.module.css";

type CatalogCardProps = {
  item: StudyMenuItem;
  /** Строка под названием: состав в справочнике, категории в редакторе. */
  caption: string;
  /** Плашка на фото: метка позиции или «Скрыта». */
  badge?: string;
  isDimmed?: boolean;
  /** Один обработчик на весь каталог: карточка передаёт свою позицию, и memo не сбрасывается. */
  onOpen: (item: StudyMenuItem) => void;
  /** Стрелки порядка поверх фото, только в редакторе. Без обработчика стрелок нет. */
  onMove?: (item: StudyMenuItem, offset: -1 | 1) => void;
  canMoveBack?: boolean;
  canMoveForward?: boolean;
};

/**
 * Карточка позиции: одна и та же в справочнике и в редакторе.
 * В каталоге их больше сотни, поэтому карточка не перерисовывается, пока не поменялись её данные.
 */
function CatalogCard({ item, caption, badge, isDimmed, onOpen, onMove, canMoveBack, canMoveForward }: CatalogCardProps) {
  const imageUrl = useStudyMenuImage(item, "thumb");
  const hasImage = Boolean(item.imageVersion);

  return (
    <article className={styles.card} data-dimmed={isDimmed || undefined} data-with-actions={onMove ? true : undefined}>
      <button type="button" className={styles.cardButton} onClick={() => onOpen(item)}>
        <span className={styles.cardMedia}>
          {imageUrl ? (
            <img src={imageUrl} alt="" loading="lazy" decoding="async" />
          ) : hasImage ? null : (
            <RestaurantMenuRoundedIcon className={styles.cardPlaceholder} aria-hidden="true" />
          )}
        </span>
        <span className={styles.cardBody}>
          <span className={styles.cardTitle}>{item.title}</span>
          {caption ? <span className={styles.cardCaption}>{caption}</span> : null}
        </span>
        {/* После текста, чтобы название карточки для скринридера начиналось с позиции, а не с метки. */}
        {badge ? <span className={styles.cardBadge}>{badge}</span> : null}
      </button>
      {onMove ? (
        <div className={styles.cardActions}>
          <button type="button" className={styles.cardAction} aria-label={`Сдвинуть «${item.title}» раньше`} title="Раньше" disabled={!canMoveBack} onClick={() => onMove(item, -1)}>
            <ArrowBackRoundedIcon />
          </button>
          <button type="button" className={styles.cardAction} aria-label={`Сдвинуть «${item.title}» дальше`} title="Дальше" disabled={!canMoveForward} onClick={() => onMove(item, 1)}>
            <ArrowForwardRoundedIcon />
          </button>
        </div>
      ) : null}
    </article>
  );
}

export default memo(CatalogCard);
