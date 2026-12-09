/** Serve the built static Pages tree locally, preserving production metadata.
 * npm run dev -- --host 0.0.0.0 --port 4173 --strictPort
 */
import http from 'node:http';
import { createReadStream } from 'node:fs';
import { readFile, stat } from 'node:fs/promises';
import { pipeline } from 'node:stream/promises';
import { resolve, extname, sep } from 'node:path';
const args = process.argv.slice(2);
const option = (name, fallback) => args.includes(name) ? args[args.indexOf(name) + 1] : fallback;
const root = resolve('.pages-site');
const host = option('--host', '127.0.0.1');
const port = Number(option('--port', '4173'));
const types = {'.html':'text/html', '.css':'text/css', '.js':'text/javascript', '.json':'application/json', '.txt':'text/plain', '.md':'text/plain', '.xml':'application/xml', '.mp4':'video/mp4', '.webm':'video/webm', '.jpg':'image/jpeg', '.gif':'image/gif', '.svg':'image/svg+xml'};
// Only single byte ranges are needed for native video seeking. Ignore other
// range forms rather than promising multipart responses.
function videoRange(header, size) {
  const match = /^bytes=(\d*)-(\d*)$/iu.exec(header ?? '');
  if (!match || (!match[1] && !match[2])) return undefined;
  const start = match[1] ? Number(match[1]) : Math.max(size - Number(match[2]), 0);
  const end = match[1] && match[2] ? Math.min(Number(match[2]), size - 1) : size - 1;
  return start < size && start <= end ? { start, end } : null;
}

await stat(resolve(root, 'index.html'));
const server = http.createServer(async (req,res) => {
  try {
    const url = new URL(req.url, 'http://localhost');
    const path = decodeURIComponent(url.pathname).replace(/^\/teamforge-unity-collab\//, '/');
    let file = resolve(root, '.' + path);
    if (file !== root && !file.startsWith(root + sep)) { res.writeHead(403).end(); return; }
    let info = await stat(file);
    if (info.isDirectory()) {
      file = resolve(file, 'index.html');
      info = await stat(file);
    }
    const type = types[extname(file)] || 'application/octet-stream';
    if (type.startsWith('video/') && (req.method === 'GET' || req.method === 'HEAD')) {
      // The preview has no representation validators. A conditional seek
      // cannot safely append bytes to a cached copy from a previous build.
      const range = req.method === 'GET' && req.headers['if-range'] === undefined
        ? videoRange(req.headers.range, info.size) : undefined;
      const headers = { 'Content-Type':type, 'Accept-Ranges':'bytes', 'Cache-Control':'no-store' };
      if (range === null) {
        res.writeHead(416, { ...headers, 'Content-Range':`bytes */${info.size}`, 'Content-Length':0 }).end();
        return;
      }
      if (range) headers['Content-Range'] = `bytes ${range.start}-${range.end}/${info.size}`;
      headers['Content-Length'] = range ? range.end - range.start + 1 : info.size;
      res.writeHead(range ? 206 : 200, headers);
      if (req.method === 'HEAD') res.end();
      else await pipeline(createReadStream(file, range), res);
      return;
    }

    let bytes = await readFile(file);
    // Only the local preview response is rewritten. Build output retains canonical URLs.
    if (/text\/|json|xml/.test(type)) bytes = Buffer.from(bytes.toString().replaceAll('https://eun-si123.github.io/teamforge-unity-collab/', '/'));
    res.writeHead(200, {'Content-Type':type,'Content-Length':bytes.length,'Cache-Control':'no-store'}).end(bytes);
  } catch {
    if (res.destroyed) return;
    if (res.headersSent) res.destroy();
    else res.writeHead(404,{'Content-Type':'text/plain'}).end('Not found');
  }
});
server.listen(port,host,()=>console.log(`Static Pages preview listening on ${server.address().port}`));
