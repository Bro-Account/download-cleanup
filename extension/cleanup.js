// Firefox exposes the promise-based browser.* namespace; Chromium exposes
// browser.* from Chrome 148 on, and promise-based chrome.* before that.
const extensionApi = globalThis.browser ?? globalThis.chrome;

const queueElement = document.getElementById("queue");
const summaryElement = document.getElementById("summary");
const emptyTemplate = document.getElementById("emptyTemplate");
const settingsButton = document.getElementById("settingsButton");

const CARD_ACTION_DELAY_MS = 2000;

settingsButton.addEventListener("click", async () => {
  await extensionApi.runtime.openOptionsPage();
});

extensionApi.storage.onChanged.addListener((changes, areaName) => {
  if (areaName === "local" && changes.cleanupQueue) {
    render();
  }
});

render();

async function render() {
  let response;

  try {
    response = await extensionApi.runtime.sendMessage({ type: "getQueue" });
  } catch (error) {
    console.error("Unable to load the cleanup queue:", error);
    response = null;
  }

  const queue = response?.queue || [];

  const actionsBlocked = queue.some(isCardActionBlocked);

  settingsButton.disabled = actionsBlocked;

  for (const card of queue) {
    if (isCardActionBlocked(card)) {
      scheduleCardRefresh(card);
    }
  }

  queueElement.replaceChildren();

  if (queue.length === 0) {
    queueElement.append(emptyTemplate.content.cloneNode(true));
    summaryElement.textContent = "No items awaiting review.";
    return;
  }

  const pending = queue.filter(
    (card) => card.status === "ready" || card.status === "replace-failed"
  ).length;

  const completed = queue.length - pending;

  const pendingText =
    pending === 1
      ? "1 item awaiting review."
      : `${pending} items awaiting review.`;

  const completedText =
    completed === 1
      ? " 1 recent cleanup result."
      : completed > 1
        ? ` ${completed} recent cleanup results.`
        : "";

  summaryElement.textContent = pendingText + completedText;

  for (const card of queue) {
    queueElement.append(renderCard(card, actionsBlocked));
  }
}

function renderCard(card, actionsBlocked) {
  const isNew = isCardActionBlocked(card);

  const section = createElement(
    "section",
    isNew ? "card is-new" : "card"
  );

  const cardHeader = createElement("div", "card-header");

  const title = createElement("h2");
  title.textContent = "Download cleanup";

  const dismissButton = button(
    "Dismiss",
    async () => {
      await sendAndRefresh({
        type: "dismissCard",
        cardId: card.id
      });
    },
    "secondary",
    actionsBlocked
  );

  cardHeader.append(title, dismissButton);
  section.append(cardHeader);

  const openButton = button(
    "Open",
    async () => {
      await sendAndRefresh({
        type: "openDownloadedFile",
        cardId: card.id
      });
    },
    "open",
    actionsBlocked
  );

  section.append(
    labeledValueWithAction(
      "Downloaded",
      fileWithSize(card.downloadedPath, card.downloadedSizeBytes),
      openButton
    )
  );

  section.append(labeledValue("Folder", card.managedDirectory));

  if (card.extractedFrom) {
    section.append(
      labeledValue("Extracted from", basename(card.extractedFrom))
    );
  }

  if (card.kind === "versioned") {
    section.append(labeledValue("Match pattern", card.pattern));

    const alwaysOption = checkboxOption(
      "Always clean all older exact matches for this pattern",
      actionsBlocked
    );

    section.append(
      renderVersionedCandidates(
        card,
        actionsBlocked,
        alwaysOption.input
      )
    );

    const hasRemainingCandidates = card.candidates?.some(
      (candidate) => candidate.status !== "deleted"
    );

    if (hasRemainingCandidates) {
      section.append(alwaysOption.element);
    }
  }

  if (card.kind === "stableNameReplacement") {
    const canClean =
      card.status === "ready" ||
      card.status === "replace-failed";

    if (canClean) {
      const alwaysOption = checkboxOption(
        "Always clean this exact filename",
        actionsBlocked
      );

      const cleanButton = button(
        "Clean",
        async () => {
          if (alwaysOption.input.checked) {
            await sendAndRefresh({
              type: "alwaysReplaceStableName",
              cardId: card.id
            });
            return;
          }

          await sendAndRefresh({
            type: "replaceStableName",
            cardId: card.id
          });
        },
        "danger",
        actionsBlocked
      );

      section.append(
        labeledValueWithAction(
          "Existing file",
          fileWithSize(card.canonicalPath, card.canonicalSizeBytes),
          cleanButton
        )
      );

      section.append(alwaysOption.element);
    } else {
      section.append(
        labeledValue(
          "Cleanup result",
          "Existing file replaced"
        )
      );
    }
  }

  if (card.message) {
    const message = createElement(
      "p",
      String(card.status || "").includes("failed")
        ? "message error"
        : "message"
    );

    message.textContent = card.message;
    section.append(message);
  }

  return section;
}

function renderVersionedCandidates(card, actionsBlocked, alwaysCheckbox) {
  const wrapper = createElement("div", "candidate-list");

  if (!card.candidates?.length) {
    const none = createElement("p", "message");
    none.textContent = "No older exact matches remain.";
    wrapper.append(none);
    return wrapper;
  }

  for (const candidate of card.candidates) {
    const row = createElement("div", "candidate-row");

    const name = createElement("div");

    const filename = createElement("strong");
    filename.textContent = fileWithSize(
      candidate.path,
      candidate.sizeBytes
    );

    const version = createElement("span", "version");
    version.textContent = `Version ${candidate.version}`;

    name.append(filename, version);

    if (candidate.status === "deleted") {
      const deleted = createElement("span", "deleted");
      deleted.textContent = "Cleaned";

      row.append(name, deleted);
      wrapper.append(row);
      continue;
    }

    const cleanButton = button(
      "Clean",
      async () => {
        if (alwaysCheckbox.checked) {
          await sendAndRefresh({
            type: "alwaysDeleteVersioned",
            cardId: card.id
          });
          return;
        }

        await sendAndRefresh({
          type: "deleteCandidate",
          cardId: card.id,
          path: candidate.path
        });
      },
      "danger",
      actionsBlocked
    );

    row.append(name, cleanButton);
    wrapper.append(row);
  }

  return wrapper;
}

function checkboxOption(label, disabled) {
  const wrapper = createElement("label", "always-option");

  const input = document.createElement("input");
  input.type = "checkbox";
  input.disabled = disabled;

  const text = document.createElement("span");
  text.textContent = label;

  wrapper.append(input, text);

  return {
    element: wrapper,
    input
  };
}

function isCardActionBlocked(card) {
  const createdAt = new Date(card.createdAt).getTime();

  if (!Number.isFinite(createdAt)) {
    return false;
  }

  return Date.now() < createdAt + CARD_ACTION_DELAY_MS;
}

function scheduleCardRefresh(card) {
  const createdAt = new Date(card.createdAt).getTime();
  const remaining = createdAt + CARD_ACTION_DELAY_MS - Date.now();

  if (remaining > 0) {
    window.setTimeout(render, remaining + 30);
  }
}

async function sendAndRefresh(message) {
  try {
    const response = await extensionApi.runtime.sendMessage(message);

    if (!response?.ok) {
      window.alert(response?.error || "The requested operation failed.");
    }
  } catch (error) {
    window.alert(String(error.message || error));
  }

  await render();
}

function labeledValue(label, value) {
  const wrapper = createElement("div", "field");

  const labelElement = createElement("span", "field-label");
  labelElement.textContent = label;

  const valueElement = createElement("code");
  valueElement.textContent = value;

  wrapper.append(labelElement, valueElement);

  return wrapper;
}

function labeledValueWithAction(label, value, action) {
  const wrapper = createElement("div", "field field-with-action");

  const labelElement = createElement("span", "field-label");
  labelElement.textContent = label;

  const valueElement = createElement("code");
  valueElement.textContent = value;

  const actionElement = createElement("div", "file-action");
  actionElement.append(action);

  wrapper.append(labelElement, valueElement, actionElement);

  return wrapper;
}

function fileWithSize(path, sizeBytes) {
  const filename = basename(path);
  const size = formatFileSize(sizeBytes);

  return size ? `${filename} · ${size}` : filename;
}

function formatFileSize(sizeBytes) {
  if (
    sizeBytes === undefined ||
    sizeBytes === null ||
    !Number.isFinite(Number(sizeBytes))
  ) {
    return "";
  }

  const bytes = Number(sizeBytes);

  if (bytes < 1024) {
    return `${bytes} B`;
  }

  const units = ["KB", "MB", "GB", "TB"];
  let value = bytes / 1024;
  let unitIndex = 0;

  while (value >= 1024 && unitIndex < units.length - 1) {
    value /= 1024;
    unitIndex += 1;
  }

  return `${value.toFixed(value >= 100 ? 0 : 1)} ${units[unitIndex]}`;
}

function basename(path) {
  return String(path).split(/[\\/]/).pop();
}

function button(label, onClick, className = "", disabled = false) {
  const element = createElement("button", className);
  element.textContent = label;
  element.disabled = disabled;
  element.addEventListener("click", onClick);
  return element;
}

function createElement(tagName, className = "") {
  const element = document.createElement(tagName);

  if (className) {
    element.className = className;
  }

  return element;
}
