import { describe, expect, it } from "vitest";
import { Provider } from "react-redux";
import { configureStore } from "@reduxjs/toolkit";
import { render, screen } from "@testing-library/react";
import Footer from "../../Components/Footer/Footer";

function renderFooter(fullName: string | null) {
  const preloadedState = { auth: { fullName } };
  const store = configureStore({ reducer: () => preloadedState, preloadedState });
  return render(
    <Provider store={store}>
      <Footer />
    </Provider>,
  );
}

describe("Footer", () => {
  it("shows who is signed in", () => {
    renderFooter("Иванов Иван Иванович");

    expect(screen.getByRole("contentinfo")).toHaveTextContent("Иванов Иван Иванович");
  });

  it("shows no name when it is unknown", () => {
    renderFooter("  ");

    expect(screen.getByRole("contentinfo").querySelector(".main_footer_user")).toBeNull();
  });
});
