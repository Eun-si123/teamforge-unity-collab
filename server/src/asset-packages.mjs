import { validateEnvelope, validateText } from "./protocol.mjs";

// The Unity packages that someone installed, changed or removed during this
// Session (#1143), by name. A package runs code, so nothing is installed for
// anyone: teammates are told what and by whom, and each decides. Only a name
// and a version travel, so everyone gets it from the registries that their own
// Project trusts, never from an address that a teammate chose.

const MAXIMUM_PACKAGES = 256;
const MAXIMUM_AT_ONCE = 50;
export const MAXIMUM_ASSET_PACKAGE_BYTES = 262_144;

const NAME = /^[a-z0-9][a-z0-9_-]*(?:\.[a-z0-9_-]+)+$/;
const VERSION = /^\d{1,9}\.\d{1,9}\.\d{1,9}(?:[-+][0-9A-Za-z.+-]{1,64})?$/;

/** An empty version means that it was removed. */
const isPackage = item => item !== null && typeof item === "object" && typeof item.name === "string" && item.name.length <= 214 && NAME.test(item.name) &&
  typeof item.version === "string" && (item.version === "" || VERSION.test(item.version));
const areDifferent = items => new Set(items.map(item => item.name)).size === items.length;

export function validateAssetPackages(message) {
  const { packages } = message;
  return validateEnvelope(message) ?? validateText(message.requestId, "requestId", 128) ?? validateText(message.userId, "userId", 128) ??
    (Array.isArray(packages) && packages.length > 0 && packages.length <= MAXIMUM_AT_ONCE && packages.every(isPackage) && areDifferent(packages) ? null
      : `packages must name 1-${MAXIMUM_AT_ONCE} different packages, each with the version of a registry or an empty one.`);
}

/** What changed, with who did it, or null when the Session cannot hold more. */
export function commitAssetPackages(session, packages, by) {
  const changed = packages.filter(({ name, version }) => session.assetPackages.get(name)?.version !== version)
    .map(({ name, version }) => Object.freeze({ name, version, by }));
  if (session.assetPackages.size + changed.filter(({ name }) => !session.assetPackages.has(name)).length > MAXIMUM_PACKAGES) return null;
  for (const item of changed) session.assetPackages.set(item.name, item);
  return changed;
}

export function restoreAssetPackages(session, packages) {
  if (packages === undefined) return;
  if (!Array.isArray(packages) || !packages.every(item => isPackage(item) && validateText(item.by, "by", 64) === null) || !areDifferent(packages) ||
      packages.some(item => commitAssetPackages(session, [item], item.by) === null))
    throw new Error("The stored realtime Session has invalid packages.");
}
