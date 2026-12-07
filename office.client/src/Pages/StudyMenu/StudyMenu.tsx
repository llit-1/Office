import { useEffect } from "react";
import EditRoundedIcon from "@mui/icons-material/EditRounded";
import { useDispatch, useSelector } from "react-redux";
import { Link } from "react-router-dom";
import { hasRequiredRole } from "../../App/access";
import type { RootState } from "../../Store";
import { pathSet, visibleSet } from "../../Store/stateForBackButtonSlice";
import { titleSet } from "../../Store/stateForPageTitleSlice";
import StudyMenuContent from "./components/StudyMenuContent";
import { STUDY_MENU_EDITOR_ROLE } from "./studyMenuRoles";
import styles from "./StudyMenu.module.css";

/** Учебное меню внутри портала, с шапкой и боковым меню. */
export default function StudyMenu() {
  const dispatch = useDispatch();
  const roles = useSelector((state: RootState) => state.userData.roles);
  const canEdit = hasRequiredRole(roles, STUDY_MENU_EDITOR_ROLE);

  useEffect(() => {
    dispatch(pathSet({ path: "/Main" }));
    dispatch(visibleSet({ visible: true }));
    dispatch(titleSet({ title: "Учебное меню" }));
  }, [dispatch]);

  return (
    <div className={styles.page}>
      <StudyMenuContent
        actions={canEdit ? (
          <Link to="/StudyMenu/Edit" className={styles.iconLink} aria-label="Редактировать меню" title="Редактировать меню">
            <EditRoundedIcon />
          </Link>
        ) : null}
      />
    </div>
  );
}
