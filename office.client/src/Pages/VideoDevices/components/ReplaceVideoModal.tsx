import Modal from "../../../Components/Modal/Modal";
import Button from "../../../Components/Button/Button";
import Select from "../../../Components/Select/Select";
import styles from "../VideoDevices.module.css";

type ReplaceVideoModalProps = {
  isOpen: boolean;
  usedVideoNames: string[];
  /** Все видео библиотеки: заменить можно и на то, что ещё не стоит ни на одной приставке. */
  libraryVideoNames: string[];
  replaceFromVideo: string;
  replaceToVideo: string;
  onReplaceFromVideoChange: (value: string) => void;
  onReplaceToVideoChange: (value: string) => void;
  onClose: () => void;
  onReplace: () => void;
};

export default function ReplaceVideoModal({
  isOpen,
  usedVideoNames,
  libraryVideoNames,
  replaceFromVideo,
  replaceToVideo,
  onReplaceFromVideoChange,
  onReplaceToVideoChange,
  onClose,
  onReplace,
}: ReplaceVideoModalProps) {
  const usedOptions = usedVideoNames.map((name) => ({ value: name, label: name }));
  const libraryOptions = libraryVideoNames.map((name) => ({ value: name, label: name }));

  return (
    <Modal isOpen={isOpen} onClose={onClose} title="Замена видео" panelClassName={styles.replaceModalPanel}>
      <div className={styles.form}>
        <Select
          label="Что заменить"
          name="replaceFrom"
          search
          value={replaceFromVideo}
          options={usedOptions}
          placeholder="Выберите видео"
          onChange={(event) => onReplaceFromVideoChange(event.target.value)}
        />
        <Select
          label="На что заменить"
          name="replaceTo"
          search
          value={replaceToVideo}
          options={libraryOptions}
          placeholder="Выберите видео"
          onChange={(event) => onReplaceToVideoChange(event.target.value)}
        />
        <div className={styles.modalActions}>
          <Button variant="secondary" onClick={onClose}>
            Отмена
          </Button>
          <Button variant="primary" onClick={onReplace} disabled={!replaceFromVideo || !replaceToVideo}>
            Заменить
          </Button>
        </div>
      </div>
    </Modal>
  );
}
