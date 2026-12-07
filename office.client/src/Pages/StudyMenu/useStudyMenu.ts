import { useCallback, useEffect, useState } from "react";
import { getFriendlyErrorMessage } from "../../Services/api";
import type { StudyMenu } from "./studyMenu.types";

type StudyMenuState =
  | { status: "loading" }
  | { status: "error"; message: string }
  | { status: "ready"; menu: StudyMenu };

export function useStudyMenu(loadMenu: () => Promise<StudyMenu>) {
  const [state, setState] = useState<StudyMenuState>({ status: "loading" });
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    let cancelled = false;

    loadMenu()
      .then((menu) => {
        if (!cancelled) setState({ status: "ready", menu });
      })
      .catch((error: unknown) => {
        if (!cancelled) setState({ status: "error", message: getFriendlyErrorMessage(error, "Не удалось загрузить меню.") });
      });

    return () => {
      cancelled = true;
    };
  }, [loadMenu, attempt]);

  const reload = useCallback(() => {
    setState({ status: "loading" });
    setAttempt((current) => current + 1);
  }, []);

  return { state, reload, setState };
}
