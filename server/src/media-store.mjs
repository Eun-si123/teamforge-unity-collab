import { createHash } from "node:crypto";
import { constants, lstatSync, mkdirSync, readdirSync, rmSync, statfsSync } from "node:fs";
import { open, rename } from "node:fs/promises";
import path from "node:path";
import { HEAD_BYTES } from "./asset-media.mjs";

// The contents of one Session's media files, by SHA-256 (#1143): in memory,
// or in a directory for a Session that is kept on disk. A file is only here
// once all of it arrived and matches its name. One that was read from disk by
// an earlier run is checked again before it is given to anyone.

const CONTENT = /^[0-9a-f]{64}$/;
const PART = ".part";
const READ_BYTES = 1_048_576;
// Unity, the Project and the Session itself are on that disk too.
const DISK_KEPT_FREE_BYTES = 1_073_741_824;
const MAXIMUM_UPLOADS = 32;
// Someone whose connection dropped goes on where it stopped until then.
const UPLOAD_KEPT_MS = 120_000;
const NO_FOLLOW = constants.O_NOFOLLOW ?? 0;

/**
 * Where the contents of the Sessions in this database are: beside it. Whoever
 * replaces a Host's generation refuses its folder when anything but the
 * database is in there, so those are beside the folder of all generations.
 */
export function mediaFolderOf(databasePath) {
  const generation = path.dirname(databasePath);
  const generations = path.dirname(generation);
  return CONTENT.test(path.basename(generation)) && path.basename(generations) === "generations"
    ? path.join(path.dirname(generations), "media", path.basename(generation)) : `${databasePath}.media`;
}

/**
 * Every publication of a Project gets a generation of its own, and only the
 * latest is ever opened again. Removes what the earlier ones had, except for
 * the last of them: a Host whose new publication fails goes back to that one.
 * The Host notes which generations are of the same Project, since others can be in there.
 */
export function removeEarlierMedia(databasePath) {
  const own = mediaFolderOf(databasePath);
  const folder = path.dirname(own);
  if (!CONTENT.test(path.basename(own))) return;
  const isDirectory = directory => lstatSync(directory, { throwIfNoEntry: false })?.isDirectory() === true;
  try {
    const routes = path.join(path.dirname(folder), "generation-routes");
    if (!isDirectory(folder) || !isDirectory(routes)) return;
    const project = readdirSync(routes).map(name => path.join(routes, name)).find(route => isDirectory(route) && isDirectory(path.join(route, path.basename(own))));
    if (!project) return;
    const earlier = readdirSync(project).filter(name => CONTENT.test(name) && name !== path.basename(own))
      .map(name => path.join(folder, name)).filter(isDirectory)
      // A folder is as old as the last file that came into one of its Sessions.
      .map(directory => ({ directory, usedAt: Math.max(...[directory, ...readdirSync(directory).map(name => path.join(directory, name))]
        .map(entry => lstatSync(entry).mtimeMs)) }))
      .sort((left, right) => right.usedAt - left.usedAt);
    for (const { directory } of earlier.slice(1)) rmSync(directory, { recursive: true, force: true });
  } catch {
    // Something else has one of them open. The next Session tries again.
  }
}

function realDirectory(directory) {
  mkdirSync(directory, { recursive: true, mode: 0o700 });
  if (!lstatSync(directory).isDirectory()) throw new Error("The media store must be a real directory.");
}

export class MediaStore {
  #directory;
  // SHA-256 to { size, bytes } in memory, or { size, isChecked } on disk.
  #contents = new Map();
  // SHA-256 to what arrived so far, for whoever sends it.
  #uploads = new Map();
  // Writes one chunk after the other, also when an upload begins again while a
  // chunk of the one before is still being written into the same file.
  #tail = Promise.resolve();

  /** `needed` holds what the Session still refers to. Anything else on disk is left over. */
  constructor(directory = null, needed = new Set()) {
    this.#directory = directory;
    if (!directory) return;
    let names = [];
    // One that cannot be read holds nothing: its files are asked for again.
    try { names = lstatSync(directory).isDirectory() ? readdirSync(directory) : []; } catch {}
    for (const name of names) {
      const entry = lstatSync(path.join(directory, name), { throwIfNoEntry: false });
      if (CONTENT.test(name) && needed.has(name) && entry?.isFile()) this.#contents.set(name, { size: entry.size, isChecked: false });
      else if (CONTENT.test(name.replace(PART, ""))) this.#remove(path.join(directory, name));
    }
  }

  has(sha256, size) { return this.#contents.get(sha256)?.size === size; }

  /** Bytes that others are sending, besides `except`. */
  uploadingBytes(except) {
    let bytes = 0;
    for (const [sha256, upload] of this.#uploads) if (sha256 !== except) bytes += upload.size;
    return bytes;
  }

  /** Whether the disk can take these contents too, besides what others are sending. */
  hasRoomFor(sha256, size) {
    if (!this.#directory || this.#uploads.has(sha256)) return true;
    let folder = this.#directory;
    while (!lstatSync(folder, { throwIfNoEntry: false }) && folder !== path.dirname(folder)) folder = path.dirname(folder);
    // Where that cannot be told, writing tells.
    try {
      const { bavail, bsize } = statfsSync(folder);
      let coming = size;
      for (const upload of this.#uploads.values()) coming += upload.size - upload.received;
      return bavail * bsize >= coming + DISK_KEPT_FREE_BYTES;
    } catch { return true; }
  }

  /** Where to go on with these contents. */
  begin(sha256, size, now) {
    let upload = this.#uploads.get(sha256);
    if (upload?.size !== size) {
      if (upload) this.drop(sha256);
      if (this.#uploads.size >= MAXIMUM_UPLOADS)
        this.drop([...this.#uploads].reduce((oldest, other) => other[1].touchedAt < oldest[1].touchedAt ? other : oldest)[0]);
      upload = { size, received: 0, hash: createHash("sha256"), head: Buffer.alloc(0), parts: [] };
      this.#uploads.set(sha256, upload);
    }
    upload.touchedAt = now;
    return upload.received;
  }

  /**
   * Adds the next bytes. Resolves to where to go on, or to the size once all
   * of it is here; to -1 when it turned out to be something else.
   */
  append(sha256, offset, bytes, now, isRightKind) {
    const upload = this.#uploads.get(sha256);
    // Two people can send the same file. Only one of them can be next.
    const task = async () => {
      if (!upload || this.#uploads.get(sha256) !== upload) return this.#contents.get(sha256)?.size ?? 0;
      upload.touchedAt = now;
      if (offset !== upload.received) return upload.received;
      if (upload.received + bytes.length > upload.size) return this.#fail(sha256);
      if (upload.head.length < HEAD_BYTES) {
        upload.head = Buffer.concat([upload.head, bytes.subarray(0, HEAD_BYTES - upload.head.length)]);
        if (upload.head.length === Math.min(upload.size, HEAD_BYTES) && !isRightKind(upload.head)) return this.#fail(sha256);
      }
      if (this.#directory) await this.#write(sha256, offset, bytes, upload.size);
      else upload.parts.push(bytes);
      if (this.#uploads.get(sha256) !== upload) {
        // Dropped while it was written. Nobody else would remove it.
        if (this.#directory && !this.#uploads.has(sha256)) this.#remove(this.#file(sha256) + PART);
        return 0;
      }
      upload.hash.update(bytes);
      upload.received += bytes.length;
      if (upload.received < upload.size) return upload.received;
      if (upload.hash.digest("hex") !== sha256) return this.#fail(sha256);
      if (this.#directory) await rename(this.#file(sha256) + PART, this.#file(sha256));
      this.#uploads.delete(sha256);
      this.#contents.set(sha256, this.#directory ? { size: upload.size, isChecked: true } : { size: upload.size, bytes: Buffer.concat(upload.parts) });
      return upload.size;
    };
    const done = this.#tail.then(task);
    this.#tail = done.catch(() => { if (this.#uploads.get(sha256) === upload) this.drop(sha256); });
    return done;
  }

  /** A part of a file, or null when it is not here any more or was damaged. */
  async read(sha256, offset, length) {
    const content = this.#contents.get(sha256);
    if (!content || offset >= content.size) return null;
    if (content.bytes) return content.bytes.subarray(offset, offset + length);
    const file = await open(this.#file(sha256), constants.O_RDONLY | NO_FOLLOW);
    try {
      if (!content.isChecked) {
        const hash = createHash("sha256");
        const buffer = Buffer.allocUnsafe(READ_BYTES);
        for (let at = 0, count; (count = (await file.read(buffer, 0, READ_BYTES, at)).bytesRead) > 0; at += count) hash.update(buffer.subarray(0, count));
        if (hash.digest("hex") !== sha256) {
          // Whoever has the file can send it again, or has while this was read.
          if (this.#contents.get(sha256) === content) this.#contents.delete(sha256);
          return null;
        }
        content.isChecked = true;
      }
      const bytes = Buffer.allocUnsafe(Math.min(length, content.size - offset));
      const { bytesRead } = await file.read(bytes, 0, bytes.length, offset);
      return bytesRead === bytes.length ? bytes : null;
    } finally {
      await file.close();
    }
  }

  drop(sha256) {
    // Also what a first chunk left when the disk was full.
    if (this.#uploads.delete(sha256) && this.#directory) this.#remove(this.#file(sha256) + PART);
  }

  /** Forgets what nobody went on sending. */
  expire(now) {
    for (const [sha256, upload] of this.#uploads) if (now - upload.touchedAt > UPLOAD_KEPT_MS) this.drop(sha256);
  }

  /** Forgets the contents the Session has no use for any more. */
  keepOnly(needed) {
    for (const sha256 of this.#contents.keys()) {
      if (needed.has(sha256)) continue;
      this.#contents.delete(sha256);
      if (this.#directory) this.#remove(this.#file(sha256));
    }
  }

  #file(sha256) { return path.join(this.#directory, sha256); }

  #fail(sha256) {
    this.drop(sha256);
    return -1;
  }

  #remove(file) {
    // What is still open is removed when the Session is opened again.
    try { rmSync(file, { force: true }); } catch {}
  }

  async #write(sha256, offset, bytes, size) {
    if (offset === 0) {
      realDirectory(path.dirname(this.#directory));
      realDirectory(this.#directory);
    }
    const file = await open(this.#file(sha256) + PART, constants.O_WRONLY | constants.O_CREAT | NO_FOLLOW | (offset === 0 ? constants.O_TRUNC : 0), 0o600);
    try {
      for (let done = 0; done < bytes.length;)
        done += (await file.write(bytes, done, bytes.length - done, offset + done)).bytesWritten;
      if (offset + bytes.length === size) await file.sync();
    } finally {
      await file.close();
    }
  }
}
