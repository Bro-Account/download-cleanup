// Firefox exposes the promise-based browser.* namespace; Chromium exposes
// browser.* from Chrome 148 on, and promise-based chrome.* before that.
const extensionApi = globalThis.browser ?? globalThis.chrome;

const RULES_KEY = "cleanupRules";
const SETTINGS_KEY = "cleanupSettings";

const DEFAULT_SETTINGS = {
  managedDirectories: [],
  archiveExtraction: true,
  archiveLenient: false,
  archiveAllow7Zip: true,
  archiveAllowSubfolders: false
};

const versionedRulesElement = document.getElementById("versionedRules");
const stableRulesElement = document.getElementById("stableRules");
const ruleSummaryElement = document.getElementById("ruleSummary");

const managedDirectoriesElement = document.getElementById(
  "managedDirectories"
);

const addDirectoryForm = document.getElementById("addDirectoryForm");

const newManagedDirectoryInput = document.getElementById(
  "newManagedDirectory"
);

const newManagedDirectorySubdirectoriesInput = document.getElementById(
  "newManagedDirectorySubdirectories"
);

const addManagedDirectoryButton = document.getElementById(
  "addManagedDirectoryButton"
);

const directoryMessageElement = document.getElementById("directoryMessage");

const archiveExtractionEnabledInput = document.getElementById(
  "archiveExtractionEnabled"
);

const archiveLenientInput = document.getElementById("archiveLenient");

const archiveAllow7ZipInput = document.getElementById("archiveAllow7Zip");

const archiveAllowSubfoldersInput = document.getElementById(
  "archiveAllowSubfolders"
);

const addVersionedRuleForm = document.getElementById(
  "addVersionedRuleForm"
);

const newRuleDirectoryInput = document.getElementById(
  "newRuleDirectory"
);

const newRulePatternInput = document.getElementById(
  "newRulePattern"
);

const saveVersionedRuleButton = document.getElementById(
  "saveVersionedRuleButton"
);

const addRuleMessageElement = document.getElementById(
  "addRuleMessage"
);

const exportSettingsButton = document.getElementById(
  "exportSettingsButton"
);

const importSettingsButton = document.getElementById(
  "importSettingsButton"
);

const importSettingsFileInput = document.getElementById(
  "importSettingsFile"
);

const transferMessageElement = document.getElementById("transferMessage");

extensionApi.storage.onChanged.addListener((changes, areaName) => {
  if (areaName === "local" && changes[RULES_KEY]) {
    render();
  }

  if (areaName === "local" && changes[SETTINGS_KEY]) {
    renderSettings();
  }
});

addDirectoryForm.addEventListener("submit", async (event) => {
  event.preventDefault();

  const directory = normalizeDirectoryInput(newManagedDirectoryInput.value);

  const validationError = validateManagedDirectory(directory);

  if (validationError) {
    showDirectoryMessage(validationError, true);
    return;
  }

  const added = await mutateSettings((settings) => {
    const alreadyExists = settings.managedDirectories.some(
      (existing) => samePath(existing.path, directory)
    );

    if (alreadyExists) {
      return false;
    }

    settings.managedDirectories.push({
      path: directory,
      includeSubdirectories:
        newManagedDirectorySubdirectoriesInput.checked
    });

    return true;
  });

  if (!added) {
    showDirectoryMessage("This folder is already managed.", true);
    return;
  }

  newManagedDirectoryInput.value = "";
  newManagedDirectorySubdirectoriesInput.checked = true;

  showDirectoryMessage("Folder added.");
  updateAddDirectoryButtonState();
});

function normalizeDirectoryInput(value) {
  const trimmed = value.trim();
  let directory = trimmed.replace(/[\\/]+$/, "");

  // Keep the separator for filesystem roots such as C:\ or /.
  if (/^[A-Za-z]:$/.test(directory)) {
    directory += "\\";
  } else if (directory === "" && /^[\\/]+$/.test(trimmed)) {
    directory = "/";
  }

  return directory;
}

newManagedDirectoryInput.addEventListener(
  "input",
  updateAddDirectoryButtonState
);

archiveExtractionEnabledInput.addEventListener("change", () => {
  updateSetting("archiveExtraction", archiveExtractionEnabledInput.checked);
});

archiveLenientInput.addEventListener("change", () => {
  updateSetting("archiveLenient", archiveLenientInput.checked);
});

archiveAllow7ZipInput.addEventListener("change", () => {
  updateSetting("archiveAllow7Zip", archiveAllow7ZipInput.checked);
});

archiveAllowSubfoldersInput.addEventListener("change", () => {
  updateSetting(
    "archiveAllowSubfolders",
    archiveAllowSubfoldersInput.checked
  );
});

updateAddDirectoryButtonState();
renderSettings();
render();

addVersionedRuleForm.addEventListener("submit", async (event) => {
  event.preventDefault();

  const managedDirectory = newRuleDirectoryInput.value.trim();
  const pattern = newRulePatternInput.value.trim();

  const validationError = validateManualVersionedRule(
    managedDirectory,
    pattern
  );

  if (validationError) {
    showAddRuleMessage(validationError, true);
    updateSaveButtonState();
    return;
  }

  const result = await extensionApi.storage.local.get({
    [RULES_KEY]: []
  });

  const rules = result[RULES_KEY];

  const alreadyExists = rules.some(
    (rule) =>
      rule.type === "versionedExactSignature" &&
      samePath(rule.managedDirectory, managedDirectory) &&
      String(rule.pattern).toLowerCase() ===
        pattern.toLowerCase()
  );

  if (alreadyExists) {
    showAddRuleMessage(
      "An identical versioned cleanup rule already exists.",
      true
    );

    return;
  }

  rules.push({
    id: crypto.randomUUID(),
    enabled: true,
    type: "versionedExactSignature",
    managedDirectory,
    pattern,
    action: "deleteAllOlderExactMatches",
    createdAt: new Date().toISOString()
  });

  await extensionApi.storage.local.set({
    [RULES_KEY]: rules
  });

  newRulePatternInput.value = "";

  showAddRuleMessage("Rule saved and enabled.");
  updateSaveButtonState();
});

newRuleDirectoryInput.addEventListener("input", updateSaveButtonState);
newRulePatternInput.addEventListener("input", updateSaveButtonState);

exportSettingsButton.addEventListener("click", exportSettings);

importSettingsButton.addEventListener("click", () => {
  importSettingsFileInput.click();
});

importSettingsFileInput.addEventListener("change", async () => {
  const file = importSettingsFileInput.files[0];

  // Clearing the input allows picking the same file again later.
  importSettingsFileInput.value = "";

  if (!file) {
    return;
  }

  try {
    let data;

    try {
      data = JSON.parse(await file.text());
    } catch {
      throw new Error("The file is not valid JSON.");
    }

    const transfer = readTransferPayload(data);

    const confirmed = window.confirm(
      "Import replaces the rules and settings contained in the file. Continue?"
    );

    if (!confirmed) {
      showTransferMessage("Import cancelled.");
      return;
    }

    await extensionApi.storage.local.set(transfer.update);

    // The storage.onChanged listener above re-renders the page.
    const parts = [];

    if (transfer.ruleCount !== null) {
      parts.push(pluralize(transfer.ruleCount, "rule"));
    }

    if (transfer.directoryCount !== null) {
      parts.push(pluralize(transfer.directoryCount, "managed folder"));
    }

    showTransferMessage(`Imported ${parts.join(" and ")}.`);
  } catch (error) {
    showTransferMessage(error.message, true);
  }
});

async function render() {
  const result = await extensionApi.storage.local.get({
    [RULES_KEY]: []
  });

  const rules = result[RULES_KEY];

  const versionedRules = rules.filter(
    (rule) => rule.type === "versionedExactSignature"
  );

  const stableRules = rules.filter(
    (rule) => rule.type === "stableNameReplacement"
  );

  const enabledCount = rules.filter((rule) => rule.enabled).length;

  ruleSummaryElement.textContent =
    rules.length === 0
      ? "No rules configured."
      : `${enabledCount} of ${rules.length} rule${
          rules.length === 1 ? "" : "s"
        } enabled.`;

  renderVersionedRules(versionedRules);
  renderStableRules(stableRules);
}

function renderVersionedRules(rules) {
  versionedRulesElement.replaceChildren();

  if (rules.length === 0) {
    versionedRulesElement.append(
      renderEmptyState(
        "No versioned cleanup rules. Add one above, or create one from a cleanup card by checking Always before pressing Clean."
      )
    );

    return;
  }

  const table = createElement("table", "rules-table");

  const header = document.createElement("thead");
  const headerRow = document.createElement("tr");

  headerRow.append(
    tableHeader("Enabled", "enabled-column"),
    tableHeader("Filename pattern", "pattern-column"),
    tableHeader("Folder", "folder-column"),
    tableHeader("Created", "created-column"),
    tableHeader("Actions", "actions-column")
  );

  header.append(headerRow);

  const body = document.createElement("tbody");

  for (const rule of rules) {
    body.append(renderVersionedRuleRow(rule));
  }

  table.append(header, body);
  versionedRulesElement.append(table);
}

function renderStableRules(rules) {
  stableRulesElement.replaceChildren();

  if (rules.length === 0) {
    stableRulesElement.append(
      renderEmptyState(
        "No stable filename replacement rules have been created yet."
      )
    );

    return;
  }

  const table = createElement("table", "rules-table");

  const header = document.createElement("thead");
  const headerRow = document.createElement("tr");

  headerRow.append(
    tableHeader("Enabled", "enabled-column"),
    tableHeader("Canonical filename", "pattern-column"),
    tableHeader("Folder", "folder-column"),
    tableHeader("Created", "created-column"),
    tableHeader("Actions", "actions-column")
  );

  header.append(headerRow);

  const body = document.createElement("tbody");

  for (const rule of rules) {
    body.append(renderStableRuleRow(rule));
  }

  table.append(header, body);
  stableRulesElement.append(table);
}

function renderVersionedRuleRow(rule) {
  const row = createElement(
    "tr",
    rule.enabled ? "" : "disabled"
  );

  row.append(
    enabledCell(rule),
    codeCell(rule.pattern),
    codeCell(rule.managedDirectory),
    textCell(formatCreatedAt(rule.createdAt)),
    actionsCell(rule)
  );

  return row;
}

function renderStableRuleRow(rule) {
  const row = createElement(
    "tr",
    rule.enabled ? "" : "disabled"
  );

  row.append(
    enabledCell(rule),
    codeCell(basename(rule.canonicalPath)),
    codeCell(rule.managedDirectory),
    textCell(formatCreatedAt(rule.createdAt)),
    actionsCell(rule)
  );

  return row;
}

function enabledCell(rule) {
  const cell = createElement("td", "enabled-column");

  const label = createElement("label", "enabled-toggle");

  const input = document.createElement("input");
  input.type = "checkbox";
  input.checked = Boolean(rule.enabled);
  input.setAttribute(
    "aria-label",
    `Enable automatic cleanup rule: ${
      rule.pattern || basename(rule.canonicalPath)
    }`
  );

  input.addEventListener("change", async () => {
    await updateRule(rule.id, {
      enabled: input.checked
    });
  });

  const text = createElement("span");
  text.textContent = input.checked ? "Enabled" : "Disabled";

  label.append(input, text);
  cell.append(label);

  return cell;
}

function codeCell(value) {
  const cell = document.createElement("td");

  const code = createElement("code");
  code.textContent = value || "—";

  cell.append(code);

  return cell;
}

function textCell(value) {
  const cell = document.createElement("td");
  cell.textContent = value || "—";

  return cell;
}

function actionsCell(rule) {
  const cell = createElement("td", "actions-column");

  const deleteButton = button(
    "Delete rule",
    async () => {
      const confirmed = window.confirm(
        "Delete this automatic cleanup rule?"
      );

      if (!confirmed) {
        return;
      }

      await deleteRule(rule.id);
    },
    "danger"
  );

  cell.append(deleteButton);

  return cell;
}

function tableHeader(text, className = "") {
  const header = createElement("th", className);
  header.scope = "col";
  header.textContent = text;

  return header;
}

function renderEmptyState(message) {
  const emptyState = createElement("div", "empty-state");

  const paragraph = document.createElement("p");
  paragraph.textContent = message;

  emptyState.append(paragraph);

  return emptyState;
}

async function updateRule(ruleId, changes) {
  const result = await extensionApi.storage.local.get({
    [RULES_KEY]: []
  });

  const updatedRules = result[RULES_KEY].map((rule) =>
    rule.id === ruleId
      ? { ...rule, ...changes }
      : rule
  );

  await extensionApi.storage.local.set({
    [RULES_KEY]: updatedRules
  });
}

async function deleteRule(ruleId) {
  const result = await extensionApi.storage.local.get({
    [RULES_KEY]: []
  });

  const updatedRules = result[RULES_KEY].filter(
    (rule) => rule.id !== ruleId
  );

  await extensionApi.storage.local.set({
    [RULES_KEY]: updatedRules
  });
}

function updateSaveButtonState() {
  const managedDirectory = newRuleDirectoryInput.value.trim();
  const pattern = newRulePatternInput.value.trim();

  const validationError = validateManualVersionedRule(
    managedDirectory,
    pattern
  );

  const hasStartedEnteringRule =
    managedDirectory.length > 0 || pattern.length > 0;

  const isValid = !validationError;

  saveVersionedRuleButton.disabled = !isValid;
  saveVersionedRuleButton.classList.toggle("ready", isValid);

  if (!hasStartedEnteringRule) {
    showAddRuleMessage("");
    return;
  }

  if (validationError) {
    showAddRuleMessage(validationError, true);
    return;
  }

  showAddRuleMessage("Rule format is valid.");
}

function validateManualVersionedRule(managedDirectory, pattern) {
  if (!managedDirectory) {
    return "Enter the actual folder in which matching files are downloaded.";
  }

  if (!pattern) {
    return "Enter a filename pattern.";
  }

  if (/[\\/]/.test(pattern)) {
    return "The pattern must be a filename only, not a path.";
  }

  if (!/\.[^.<>"\\/|?*]+$/.test(pattern)) {
    return "The pattern must include a normal filename extension.";
  }

  const placeholders = [
    ...pattern.matchAll(/<(version|variable)>/gi)
  ];

  const versionCount = placeholders.filter(
    (match) => match[1].toLocaleLowerCase() === "version"
  ).length;

  if (versionCount !== 1) {
    return "A manual versioned rule must contain exactly one <version> placeholder.";
  }

  const literalText = pattern.replace(
    /<(version|variable)>/gi,
    ""
  );

  if (literalText.includes("<") || literalText.includes(">")) {
    return "Only <version> and <variable> placeholders are supported.";
  }

  if (/[<>:"/\\|?*]/.test(literalText)) {
    return "The pattern contains a character that is not valid in a Windows filename.";
  }

  if (/<(?:version|variable)><(?:version|variable)>/i.test(pattern)) {
    return "Placeholders must be separated by literal filename text.";
  }

  return "";
}

function showAddRuleMessage(message, isError = false) {
  addRuleMessageElement.textContent = message;
  addRuleMessageElement.classList.toggle("error", isError);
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

// Serialize read-modify-write operations on the settings object so two
// quick toggles cannot overwrite each other's change.
let settingsMutationTail = Promise.resolve();

function mutateSettings(transform) {
  const operation = settingsMutationTail.then(async () => {
    const settings = await getSettings();
    const result = transform(settings);

    await extensionApi.storage.local.set({ [SETTINGS_KEY]: settings });

    return result;
  });

  settingsMutationTail = operation.catch(() => {});

  return operation;
}

async function updateSetting(key, value) {
  await mutateSettings((settings) => {
    settings[key] = value;
  });
}

async function renderSettings() {
  const settings = await getSettings();

  archiveExtractionEnabledInput.checked = Boolean(
    settings.archiveExtraction
  );

  archiveLenientInput.checked = Boolean(settings.archiveLenient);
  archiveAllow7ZipInput.checked = Boolean(settings.archiveAllow7Zip);
  archiveAllowSubfoldersInput.checked = Boolean(
    settings.archiveAllowSubfolders
  );

  const extractionDisabled = !archiveExtractionEnabledInput.checked;

  archiveLenientInput.disabled = extractionDisabled;
  archiveAllow7ZipInput.disabled = extractionDisabled;
  archiveAllowSubfoldersInput.disabled = extractionDisabled;

  renderManagedDirectories(settings);
}

function renderManagedDirectories(settings) {
  managedDirectoriesElement.replaceChildren();

  const directories = settings.managedDirectories;

  if (directories.length === 0) {
    managedDirectoriesElement.append(
      renderEmptyState(
        "No managed folders configured. Completed downloads will not be analyzed until a folder is added."
      )
    );

    return;
  }

  const table = createElement("table", "rules-table");

  const header = document.createElement("thead");
  const headerRow = document.createElement("tr");

  headerRow.append(
    tableHeader("Folder", "folder-column"),
    tableHeader("Subdirectories", "subdirectories-column"),
    tableHeader("Actions", "actions-column")
  );

  header.append(headerRow);

  const body = document.createElement("tbody");

  for (const directory of directories) {
    const row = document.createElement("tr");

    const folderCell = createElement("td", "folder-column");
    const folderCode = createElement("code");
    folderCode.textContent = directory.path;
    folderCell.append(folderCode);

    const subdirectoriesCell = createElement(
      "td",
      "subdirectories-column"
    );

    subdirectoriesCell.append(
      renderSubdirectoriesToggle(directory, directories)
    );

    const actionsCell = createElement("td", "actions-column");

    actionsCell.append(
      button(
        "Remove",
        async () => {
          const confirmed = window.confirm(
            `Stop managing this folder?\n\n${directory.path}`
          );

          if (!confirmed) {
            return;
          }

          await updateSetting(
            "managedDirectories",
            directories.filter(
              (existing) => !samePath(existing.path, directory.path)
            )
          );
        },
        "danger"
      )
    );

    row.append(folderCell, subdirectoriesCell, actionsCell);
    body.append(row);
  }

  table.append(header, body);
  managedDirectoriesElement.append(table);
}

function renderSubdirectoriesToggle(directory, directories) {
  const label = createElement("label", "enabled-toggle");

  const input = document.createElement("input");
  input.type = "checkbox";
  input.checked = directory.includeSubdirectories !== false;
  input.setAttribute(
    "aria-label",
    `Include subdirectories for ${directory.path}`
  );

  input.addEventListener("change", async () => {
    await updateSetting(
      "managedDirectories",
      directories.map((existing) =>
        samePath(existing.path, directory.path)
          ? { ...existing, includeSubdirectories: input.checked }
          : existing
      )
    );
  });

  const text = createElement("span");
  text.textContent = input.checked ? "Included" : "Top level only";

  label.append(input, text);

  return label;
}

function validateManagedDirectory(directory) {
  if (!directory) {
    return "Enter the full path of a download folder.";
  }

  if (!/^(?:[A-Za-z]:[\\/]|\\\\|\/)/.test(directory)) {
    return "Enter an absolute path, for example C:\\Users\\you\\Downloads or /home/you/Downloads.";
  }

  return "";
}

function showDirectoryMessage(message, isError = false) {
  directoryMessageElement.textContent = message;
  directoryMessageElement.classList.toggle("error", isError);
}

function updateAddDirectoryButtonState() {
  const directory = newManagedDirectoryInput.value.trim();
  const validationError = validateManagedDirectory(directory);

  const isValid = !validationError;

  addManagedDirectoryButton.disabled = !isValid;
  addManagedDirectoryButton.classList.toggle("ready", isValid);

  if (directory.length === 0) {
    showDirectoryMessage("");
    return;
  }

  if (validationError) {
    showDirectoryMessage(validationError, true);
    return;
  }

  showDirectoryMessage("Folder path is valid.");
}

async function exportSettings() {
  const settings = await getSettings();

  const result = await extensionApi.storage.local.get({
    [RULES_KEY]: []
  });

  const payload = {
    format: "download-cleanup-settings",
    version: 1,
    exportedAt: new Date().toISOString(),
    settings,
    rules: result[RULES_KEY]
  };

  const blob = new Blob([JSON.stringify(payload, null, 2)], {
    type: "application/json"
  });

  const url = URL.createObjectURL(blob);

  const link = createElement("a");
  link.href = url;
  link.download = "download-cleanup-settings.json";
  document.body.append(link);
  link.click();
  link.remove();

  setTimeout(() => URL.revokeObjectURL(url), 1000);

  showTransferMessage(
    `Exported ${pluralize(result[RULES_KEY].length, "rule")} and ` +
      `${pluralize(settings.managedDirectories.length, "managed folder")}.`
  );
}

// Validates a transfer file and builds the storage update for it.
// Accepts both the extension's own export format and a full storage
// dump copied from the DevTools console of an older extension.
function readTransferPayload(data) {
  if (!data || typeof data !== "object" || Array.isArray(data)) {
    throw new Error(
      "The file does not contain Download Cleanup settings."
    );
  }

  let settings = null;
  let rules = null;

  if (data.format === "download-cleanup-settings") {
    if (data.version > 1) {
      throw new Error(
        "The file was written by a newer version of the extension."
      );
    }

    settings = data.settings ?? null;
    rules = data.rules ?? null;
  } else if (SETTINGS_KEY in data || RULES_KEY in data) {
    settings = data[SETTINGS_KEY] ?? null;
    rules = data[RULES_KEY] ?? null;
  } else {
    throw new Error(
      "The file does not contain Download Cleanup settings or rules."
    );
  }

  if (
    settings !== null &&
    (typeof settings !== "object" || Array.isArray(settings))
  ) {
    throw new Error("The settings in the file have an unexpected format.");
  }

  if (rules !== null && !Array.isArray(rules)) {
    throw new Error("The rules in the file have an unexpected format.");
  }

  if (rules !== null) {
    for (const rule of rules) {
      if (!rule || typeof rule !== "object" || Array.isArray(rule)) {
        throw new Error(
          "The rules in the file have an unexpected format."
        );
      }
    }
  }

  if (settings === null && rules === null) {
    throw new Error("The file contains no settings and no rules.");
  }

  const update = {};

  if (settings !== null) {
    // normalizeSettings also migrates old-format entries, for
    // example managed folders stored as plain path strings.
    update[SETTINGS_KEY] = normalizeSettings({
      ...DEFAULT_SETTINGS,
      ...settings
    });
  }

  if (rules !== null) {
    update[RULES_KEY] = rules.map(normalizeImportedRule);
  }

  return {
    update,
    ruleCount: rules === null ? null : rules.length,
    directoryCount:
      settings === null
        ? null
        : Array.isArray(settings.managedDirectories)
          ? settings.managedDirectories.length
          : 0
  };
}

// Rules from raw DevTools dumps or hand-edited files may miss fields the
// management UI depends on.
function normalizeImportedRule(rule) {
  return {
    ...rule,
    id:
      typeof rule.id === "string" && rule.id.length > 0
        ? rule.id
        : crypto.randomUUID(),
    enabled: rule.enabled !== false
  };
}

function showTransferMessage(message, isError = false) {
  transferMessageElement.textContent = message;
  transferMessageElement.classList.toggle("error", isError);
}

function pluralize(count, noun) {
  return `${count} ${noun}${count === 1 ? "" : "s"}`;
}

function formatCreatedAt(createdAt) {
  if (!createdAt) {
    return "—";
  }

  const date = new Date(createdAt);

  return Number.isNaN(date.getTime())
    ? "—"
    : date.toLocaleString();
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

function basename(path) {
  return String(path || "").split(/[\\/]/).pop();
}

function button(label, onClick, className = "") {
  const element = createElement("button", className);
  element.textContent = label;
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
