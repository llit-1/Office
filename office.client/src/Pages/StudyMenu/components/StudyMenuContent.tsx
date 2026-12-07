import type { ReactNode } from "react";
import ErrorOutlineRoundedIcon from "@mui/icons-material/ErrorOutlineRounded";
import Button from "../../../Components/Button/Button";
import LoadingSpinner from "../../../Components/LoadingSpinner/LoadingSpinner";
import StatePanel from "../../../Components/StatePanel/StatePanel";
import { fetchPublicStudyMenu } from "../studyMenu.api";
import { useStudyMenu } from "../useStudyMenu";
import ReferenceView from "./ReferenceView";
import styles from "../StudyMenu.module.css";

type StudyMenuContentProps = {
  actions?: ReactNode;
};

/** Меню с загрузкой и ошибкой: одно и то же внутри портала и на публичной странице. */
export default function StudyMenuContent({ actions }: StudyMenuContentProps) {
  const { state, reload } = useStudyMenu(fetchPublicStudyMenu);

  if (state.status === "loading") {
    return (
      <div className={styles.loading}>
        <LoadingSpinner />
      </div>
    );
  }

  if (state.status === "error") {
    return (
      <StatePanel
        tone="error"
        icon={<ErrorOutlineRoundedIcon />}
        title={state.message}
        action={<Button onClick={reload}>Повторить</Button>}
      />
    );
  }

  return <ReferenceView menu={state.menu} actions={actions} />;
}
