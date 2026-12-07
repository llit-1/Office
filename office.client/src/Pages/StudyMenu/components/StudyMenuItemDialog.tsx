import Modal from "../../../Components/Modal/Modal";
import { studyMenuImageUrl } from "../studyMenu.api";
import type { StudyMenuItem } from "../studyMenu.types";
import CompositionText from "./CompositionText";
import styles from "../StudyMenu.module.css";

type StudyMenuItemDialogProps = {
  item: StudyMenuItem | null;
  onClose: () => void;
};

export default function StudyMenuItemDialog({ item, onClose }: StudyMenuItemDialogProps) {
  const imageUrl = item ? studyMenuImageUrl(item) : null;
  const characteristics = item?.characteristics.filter((entry) => entry.title || entry.value) ?? [];

  return (
    <Modal
      isOpen={item !== null}
      onClose={onClose}
      title={item?.title}
      size="lg"
      closeOnBackdropClick
      bodyClassName={styles.dialogBody}
    >
      {item ? (
        <div className={styles.dialog}>
          {imageUrl ? (
            <img className={styles.dialogPhoto} src={imageUrl} alt={item.title} />
          ) : null}

          <div className={styles.dialogInfo}>
            {item.mark ? <span className={styles.markInline}>{item.mark}</span> : null}
            {item.composition ? <CompositionText text={item.composition} /> : null}

            {characteristics.length > 0 ? (
              <dl className={styles.characteristics}>
                {characteristics.map((entry, index) => (
                  <div key={index} className={styles.characteristic}>
                    <dt>{entry.title}</dt>
                    <dd>{entry.value}</dd>
                  </div>
                ))}
              </dl>
            ) : null}
          </div>
        </div>
      ) : null}
    </Modal>
  );
}
