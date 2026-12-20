// Firefox exposes the promise-based browser.* namespace; Chromium exposes
// browser.* from Chrome 148 on, and promise-based chrome.* before that.
const extensionApi = globalThis.browser ?? globalThis.chrome;

const HOST_NAME = "com.downloadcleanup.host";

const QUEUE_KEY = "cleanupQueue";
const RULES_KEY = "cleanupRules";
const SETTINGS_KEY = "cleanupSettings";
const WINDOW_ID_KEY = "cleanupWindowId";

const DEFAULT_SETTINGS = {
  managedDirectories: [],
  archiveExtraction: true,
  archiveLenient: false,
  archiveAllow7Zip: true,
  archiveAllowSubfolders: false,
  archiveRuleExtraction: true
};

// Serialize all read-modify-write operations on cleanupQueue. Without this,
// overlapping download and UI handlers can read the same old array and then
// overwrite each other's changes.
//
// This protects operations within one running service worker. The promise is
// not durable across an unexpected worker shutdown; storage.local remains
// the persistent source of truth.
let queueMutationTail = Promise.resolve();
// Prevent simultaneous download events from creating two cleanup windows.
let windowOperationTail = Promise.resolve();

function mutateQueue(transform) {
  const operation = queueMutationTail.then(async () => {
    const queue = await getQueue();
    const result = transform(queue);

    await extensionApi.storage.local.set({ [QUEUE_KEY]: queue });

    return result;
  });

  // A failed mutation must not prevent later mutations from running.
  queueMutationTail = operation.catch(() => {});

  return operation;
}

/**
 * A completed download becomes eligible only after Chrome has finalized it.
 */
extensionApi.downloads.onChanged.addListener(async (delta) => {
  if (delta.state?.current !== "complete") {
    return;
  }

  try {
    const [download] = await extensionApi.downloads.search({ id: delta.id });

    if (!download?.filename) {
      return;
    }

    await handleCompletedDownload(download);
  } catch (error) {
    console.error("Unable to process completed download:", error);
  }
});

/**
 * Toolbar button opens the same persistent cleanup window.
 */
extensionApi.action.onClicked.addListener(async () => {
  await openCleanupWindow({ focus: true });
});

extensionApi.windows.onRemoved.addListener(async (windowId) => {
  const stored = await extensionApi.storage.session.get(WINDOW_ID_KEY);

  if (stored[WINDOW_ID_KEY] === windowId) {
    await extensionApi.storage.session.remove(WINDOW_ID_KEY);
  }
});

extensionApi.runtime.onMessage.addListener((message, sender, sendResponse) => {
  handleUiMessage(message)
    .then(sendResponse)
    .catch((error) => {
      console.error("UI message failed:", error);
      sendResponse({ ok: false, error: error.message });
    });

  return true;
});

async function handleCompletedDownload(download) {
  const [versionedRules, archiveRules, settings] = await Promise.all([
    getEnabledVersionedRules(),
    getEnabledArchiveRules(),
    getSettings()
  ]);

  const scan = await callNativeHost({
    type: "scanCompletedDownload",
    downloadId: download.id,
    path: download.filename,
    versionedRules,
    archiveRules,
    managedDirectories: settings.managedDirectories,
    archiveExtraction: settings.archiveExtraction,
    archiveLenient: settings.archiveLenient,
    archiveAllow7Zip: settings.archiveAllow7Zip,
    archiveAllowSubfolders: settings.archiveAllowSubfolders,
    archiveRuleExtraction: settings.archiveRuleExtraction
  });

  if (!scan.ok) {
    // Transport failures already set the badge in callNativeHost. A
    // host-reported error (for example a vanished download) does not mean
    // the helper is unavailable, so only log it.
    console.error(
      "Native helper could not scan this download:",
      scan.error || "unknown error"
    );

    return;
  }

  if (!scan.card) {
    return;
  }

  const card = scan.card;

  if (card.kind === "archiveError") {
    card.status = "extraction-failed";
    card.message =
      card.error || "The archive could not be extracted automatically.";

    await appendCard(card);
    await openCleanupWindow();

    return;
  }

  if (card.kind === "stableNameReplacement") {
    const matchingRule = await findStableReplacementRule(
      card.managedDirectory,
      card.canonicalPath
    );

    if (matchingRule) {
      const result = await callNativeHost({
        type: "replaceStableName",
        newPath: card.downloadedPath,
        canonicalPath: card.canonicalPath,
        managedDirectories: settings.managedDirectories
      });

      card.downloadedPath = result.ok
        ? card.canonicalPath
        : card.downloadedPath;

      card.canonicalSizeBytes = result.ok
        ? card.downloadedSizeBytes
        : card.canonicalSizeBytes;

      card.status = result.ok ? "auto-replaced" : "auto-replace-failed";
      card.message = result.ok
        ? "Cleaned automatically by an exact-filename rule."
        : result.error || "Automatic cleanup failed.";

      await appendCard(card);
      await openCleanupWindow();

      return;
    }
  }

  if (card.kind === "versioned") {
    const matchingRule = await findVersionedRule(
      card.managedDirectory,
      card.pattern
    );

    if (matchingRule) {
      const queuedCard = await appendCard(card);

      const result = await deleteAllVersionedCandidates(queuedCard.id, {
        automatic: true,
        messagePrefix: "Automatic exact-version rule applied."
      });

      await openCleanupWindow();

      return;
    }
  }

  await appendCard(card);
  await openCleanupWindow();
}

async function handleUiMessage(message) {
  switch (message.type) {
    case "getQueue":
      return {
        ok: true,
        queue: await getQueue()
      };

    case "deleteCandidate":
      return deleteCandidate(message.cardId, message.path);

    case "replaceStableName":
      return replaceStableName(message.cardId);

    case "openDownloadedFile":
      return openDownloadedFile(message.cardId);

    case "alwaysReplaceStableName":
      return alwaysReplaceStableName(message.cardId);

    case "alwaysDeleteVersioned":
      return alwaysDeleteVersioned(message.cardId);

    case "dismissCard":
      return dismissCard(message.cardId);

    case "openCleanupWindow":
      await openCleanupWindow();
      return { ok: true };

    default:
      throw new Error(`Unknown message type: ${message.type}`);
  }
}

async function deleteCandidate(cardId, path) {
  const settings = await getSettings();

  const result = await callNativeHost({
    type: "deleteFile",
    path,
    managedDirectories: settings.managedDirectories
  });

  if (!result.ok) {
    return result;
  }

  await updateCard(cardId, (card) => {
    const candidates = card.candidates.map((candidate) =>
      candidate.path === path
        ? { ...candidate, status: "deleted" }
        : candidate
    );

    const allDeleted = candidates.every(
      (candidate) => candidate.status === "deleted"
    );

    return {
      ...card,
      candidates,
      status: allDeleted ? "deleted" : card.status,
      message: allDeleted
        ? "All listed older exact matches were deleted."
        : card.message
    };
  });

  return { ok: true };
}

async function openDownloadedFile(cardId) {
  const card = await getCard(cardId);

  if (!card) {
    return {
      ok: false,
      error: "Cleanup card no longer exists."
    };
  }

  const settings = await getSettings();

  return callNativeHost({
    type: "openFile",
    path: card.downloadedPath,
    managedDirectories: settings.managedDirectories
  });
}

async function replaceStableName(cardId) {
  const card = await getCard(cardId);

  if (!card) {
    return { ok: false, error: "Cleanup card no longer exists." };
  }

  const settings = await getSettings();

  const result = await callNativeHost({
    type: "replaceStableName",
    newPath: card.downloadedPath,
    canonicalPath: card.canonicalPath,
    managedDirectories: settings.managedDirectories
  });

  await updateCard(cardId, (current) => ({
    ...current,
    downloadedPath: result.ok
      ? current.canonicalPath
      : current.downloadedPath,
    canonicalSizeBytes: result.ok
      ? current.downloadedSizeBytes
      : current.canonicalSizeBytes,
    status: result.ok ? "replaced" : "replace-failed",
    message: result.ok
      ? "Cleanup complete."
      : result.error || "Cleanup failed."
  }));

  return result;
}

async function alwaysReplaceStableName(cardId) {
  const card = await getCard(cardId);

  if (!card) {
    return { ok: false, error: "Cleanup card no longer exists." };
  }

  const rules = await getRules();

  const existingRule = rules.find(
    (rule) =>
      rule.type === "stableNameReplacement" &&
      samePath(rule.managedDirectory, card.managedDirectory) &&
      samePath(rule.canonicalPath, card.canonicalPath)
  );

  if (!existingRule) {
    rules.push({
      id: crypto.randomUUID(),
      enabled: true,
      type: "stableNameReplacement",
      managedDirectory: card.managedDirectory,
      canonicalPath: card.canonicalPath,
      createdAt: new Date().toISOString()
    });

    await extensionApi.storage.local.set({ [RULES_KEY]: rules });
  } else if (!existingRule.enabled) {
    // "Always" must also re-enable a rule the user disabled earlier.
    existingRule.enabled = true;
    await extensionApi.storage.local.set({ [RULES_KEY]: rules });
  }

  const result = await replaceStableName(cardId);

  if (result.ok) {
    await updateCard(cardId, (current) => ({
      ...current,
      message: "Always rule saved. Cleanup complete."
    }));
  }

  return result;
}

async function alwaysDeleteVersioned(cardId) {
  const card = await getCard(cardId);

  if (!card) {
    return { ok: false, error: "Cleanup card no longer exists." };
  }

  if (card.kind !== "versioned") {
    return {
      ok: false,
      error: "This rule can only be created from a versioned download."
    };
  }

  const rules = await getRules();

  const existingRule = rules.find(
    (rule) =>
      rule.type === "versionedExactSignature" &&
      samePath(rule.managedDirectory, card.managedDirectory) &&
      rule.pattern === card.pattern
  );

  if (!existingRule) {
    rules.push({
      id: crypto.randomUUID(),
      enabled: true,
      type: "versionedExactSignature",
      managedDirectory: card.managedDirectory,
      pattern: card.pattern,
      action: "deleteAllOlderExactMatches",
      createdAt: new Date().toISOString()
    });

    await extensionApi.storage.local.set({ [RULES_KEY]: rules });
  } else if (!existingRule.enabled) {
    // "Always" must also re-enable a rule the user disabled earlier.
    existingRule.enabled = true;
    await extensionApi.storage.local.set({ [RULES_KEY]: rules });
  }

  return deleteAllVersionedCandidates(cardId, {
    automatic: false,
    messagePrefix: "Always rule saved."
  });
}

async function deleteAllVersionedCandidates(
  cardId,
  { automatic = false, messagePrefix = "" } = {}
) {
  const card = await getCard(cardId);

  if (!card) {
    return { ok: false, error: "Cleanup card no longer exists." };
  }

  const pathsToDelete = card.candidates
    .filter((candidate) => candidate.status !== "deleted")
    .map((candidate) => candidate.path);

  if (pathsToDelete.length === 0) {
    return {
      ok: true,
      message: "No older matching files remain."
    };
  }

  const settings = await getSettings();

  const results = [];

  for (const path of pathsToDelete) {
    const result = await callNativeHost({
      type: "deleteFile",
      path,
      managedDirectories: settings.managedDirectories
    });

    results.push({
      path,
      ...result
    });
  }

  const failures = results.filter((result) => !result.ok);
  const successfulPaths = new Set(
    results
      .filter((result) => result.ok)
      .map((result) => result.path)
  );

  await updateCard(cardId, (current) => {
    const candidates = current.candidates.map((candidate) =>
      successfulPaths.has(candidate.path)
        ? { ...candidate, status: "deleted" }
        : candidate
    );

    const deletedCount = successfulPaths.size;

    return {
      ...current,
      candidates,
      status:
        failures.length === 0
          ? automatic
            ? "auto-deleted"
            : "deleted"
          : automatic
            ? "auto-delete-partial"
            : "delete-partial",
      message:
        failures.length === 0
          ? `${messagePrefix} Deleted ${deletedCount} older exact match${
              deletedCount === 1 ? "" : "es"
            }.`
          : `${messagePrefix} Deleted ${deletedCount} file${
              deletedCount === 1 ? "" : "s"
            }, but ${failures.length} deletion${
              failures.length === 1 ? "" : "s"
            } failed.`
    };
  });

  return {
    ok: failures.length === 0,
    error:
      failures.length > 0
        ? failures.map((failure) => failure.error).join("\n")
        : undefined
  };
}

async function dismissCard(cardId) {
  await mutateQueue((queue) => {
    const index = queue.findIndex((card) => card.id === cardId);

    if (index !== -1) {
      queue.splice(index, 1);
    }
  });

  return { ok: true };
}

async function callNativeHost(message) {
  try {
    const response = await extensionApi.runtime.sendNativeMessage(HOST_NAME, message);

    if (!response || typeof response !== "object" || Array.isArray(response)) {
      throw new Error("The native helper returned an invalid response.");
    }

    await clearNativeHostError();

    return response;
  } catch (error) {
    const detail =
      "Could not communicate with the Download Cleanup native helper. " +
      String(error.message || error);

    await showNativeHostError(detail);

    return {
      ok: false,
      error: detail,
      nativeTransportError: true
    };
  }
}

async function showNativeHostError(detail) {
  console.error(
    `${detail} Re-run the Download Cleanup installer, then reload the extension.`
  );

  try {
    await extensionApi.action.setBadgeBackgroundColor({ color: "#c62828" });
    await extensionApi.action.setBadgeText({ text: "!" });
    await extensionApi.action.setTitle({
      title: "Download Cleanup: native helper unavailable"
    });
  } catch (error) {
    console.error("Unable to update the Download Cleanup error badge:", error);
  }
}

async function clearNativeHostError() {
  try {
    await extensionApi.action.setBadgeText({ text: "" });
    await extensionApi.action.setTitle({ title: "Open Download Cleanup" });
  } catch (error) {
    console.error("Unable to clear the Download Cleanup error badge:", error);
  }
}

async function appendCard(card) {
  return mutateQueue((queue) => {
    const queuedCard = {
      ...card,
      id: crypto.randomUUID(),
      createdAt: new Date().toISOString(),
      status: card.status || "ready"
    };

    queue.unshift(queuedCard);

    return queuedCard;
  });
}

async function getQueue() {
  const result = await extensionApi.storage.local.get({
    [QUEUE_KEY]: []
  });

  return result[QUEUE_KEY];
}

async function getCard(cardId) {
  const queue = await getQueue();
  return queue.find((card) => card.id === cardId);
}

async function updateCard(cardId, transform) {
  await mutateQueue((queue) => {
    const index = queue.findIndex((card) => card.id === cardId);

    if (index !== -1) {
      queue[index] = transform(queue[index]);
    }
  });
}

async function getRules() {
  const result = await extensionApi.storage.local.get({
    [RULES_KEY]: []
  });

  return result[RULES_KEY];
}

async function getSettings() {
  const result = await extensionApi.storage.local.get({
    [SETTINGS_KEY]: DEFAULT_SETTINGS
  });

  return normalizeSettings({ ...DEFAULT_SETTINGS, ...result[SETTINGS_KEY] });
}

// Managed folders were once stored as plain path strings; every entry is
// now an object with its own subdirectory inclusion flag.
function normalizeSettings(settings) {
  const directories = Array.isArray(settings.managedDirectories)
    ? settings.managedDirectories
    : [];

  return {
    ...settings,
    managedDirectories: directories
      .map((entry) =>
        typeof entry === "string"
          ? { path: entry, includeSubdirectories: true }
          : {
              path: String(entry?.path || ""),
              includeSubdirectories: entry?.includeSubdirectories !== false
            }
      )
      .filter((entry) => entry.path)
  };
}

async function getEnabledVersionedRules() {
  const rules = await getRules();

  return rules
    .filter(
      (rule) =>
        rule.enabled &&
        rule.type === "versionedExactSignature" &&
        typeof rule.managedDirectory === "string" &&
        typeof rule.pattern === "string"
    )
    .map((rule) => ({
      managedDirectory: rule.managedDirectory,
      pattern: rule.pattern
    }));
}

async function getEnabledArchiveRules() {
  const rules = await getRules();

  return rules
    .filter(
      (rule) =>
        rule.enabled &&
        rule.type === "archiveExtraction" &&
        typeof rule.managedDirectory === "string" &&
        typeof rule.pattern === "string"
    )
    .map((rule) => ({
      managedDirectory: rule.managedDirectory,
      pattern: rule.pattern,
      replaceExisting: rule.replaceExisting === true
    }));
}

async function findStableReplacementRule(managedDirectory, canonicalPath) {
  const rules = await getRules();

  return rules.find(
    (rule) =>
      rule.enabled &&
      rule.type === "stableNameReplacement" &&
      samePath(rule.managedDirectory, managedDirectory) &&
      samePath(rule.canonicalPath, canonicalPath)
  );
}

async function findVersionedRule(managedDirectory, pattern) {
  const rules = await getRules();

  return rules.find(
    (rule) =>
      rule.enabled &&
      rule.type === "versionedExactSignature" &&
      samePath(rule.managedDirectory, managedDirectory) &&
      rule.pattern === pattern
  );
}

// Windows paths are case-insensitive; Unix paths are not. Paths coming from
// a Windows machine always start with a drive letter or a UNC prefix.
function samePath(left, right) {
  const leftValue = String(left);
  const rightValue = String(right);

  const windowsStyle =
    /^[A-Za-z]:[\\/]/.test(leftValue) ||
    /^[A-Za-z]:[\\/]/.test(rightValue) ||
    leftValue.startsWith("\\\\") ||
    rightValue.startsWith("\\\\");

  return windowsStyle
    ? leftValue.toLowerCase() === rightValue.toLowerCase()
    : leftValue === rightValue;
}

function openCleanupWindow({ focus = false } = {}) {
  const operation = windowOperationTail.then(async () => {
    const stored = await extensionApi.storage.session.get(WINDOW_ID_KEY);
    const existingId = stored[WINDOW_ID_KEY];

    if (existingId != null) {
      try {
        // Checking existence does not bring an existing window to the front.
        await extensionApi.windows.get(existingId);

        if (focus) {
          await extensionApi.windows.update(existingId, { focused: true });
        }

        return;
      } catch {
        // The previously stored window no longer exists.
        await extensionApi.storage.session.remove(WINDOW_ID_KEY);
      }
    }

    const created = await extensionApi.windows.create({
      url: extensionApi.runtime.getURL("cleanup.html"),
      type: "popup",
      width: 760,
      height: 700,
      focused: focus
    });

    if (created?.id == null) {
      throw new Error("Could not create the Download Cleanup window.");
    }

    await extensionApi.storage.session.set({
      [WINDOW_ID_KEY]: created.id
    });
  });

  // Keep later open requests functional if one request fails.
  windowOperationTail = operation.catch(() => {});

  return operation;
}
