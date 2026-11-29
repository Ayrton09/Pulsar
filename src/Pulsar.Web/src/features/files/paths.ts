/**
 * File manager paths, as the panel takes them: relative to the server directory, forward slashes, '' for the server
 * directory itself. The panel and the node check every path again; these helpers only build them and catch obvious
 * mistakes in names before a request.
 */
export function joinPath(directory: string, name: string): string {
  return directory === '' ? name : `${directory}/${name}`;
}

export function parentPath(path: string): string {
  const slash = path.lastIndexOf('/');
  return slash < 0 ? '' : path.slice(0, slash);
}

export function baseName(path: string): string {
  return path.slice(path.lastIndexOf('/') + 1);
}

/** Each folder on the way to `path`, for breadcrumbs: [{ name, path }]. */
export function breadcrumbs(path: string): { name: string; path: string }[] {
  if (path === '') {
    return [];
  }
  const parts = path.split('/');
  return parts.map((name, i) => ({ name, path: parts.slice(0, i + 1).join('/') }));
}

export { visibleName } from '../../lib/visibleText';

const RESERVED = /^(con|prn|aux|nul|conin\$|conout\$|com[0-9¹²³]|lpt[0-9¹²³])$/i;

export type NameProblem = 'empty' | 'characters' | 'charactersLinux' | 'dots' | 'dotsLinux' | 'reserved' | 'length';

/**
 * Why `name` would be refused as a file or folder name on a server of a node with `platform` (`linux-x64`, `windows-x64`);
 * null when it is fine. A node that is not a Linux one, or whose platform is not known (a user who may not see nodes), gets
 * Windows's rules, the stricter: a colon, a trailing dot or space and the device names (CON, NUL, COM1…) are names only on
 * Linux, where the panel and the node take them.
 */
export function nameProblem(name: string, platform?: string): NameProblem | null {
  const linux = platform === 'linux-x64';
  if (name.trim() === '') {
    return 'empty';
  }
  if (name.length > 255) {
    return 'length';
  }
  // eslint-disable-next-line no-control-regex
  if ((linux ? /[\\/*?"<>|\u0000-\u001f\u007f]/ : /[\\/:*?"<>|\u0000-\u001f\u007f]/).test(name)) {
    return linux ? 'charactersLinux' : 'characters';
  }
  if (name === '.' || name === '..' || name.startsWith(' ') || (!linux && (name.endsWith(' ') || name.endsWith('.')))) {
    return linux ? 'dotsLinux' : 'dots';
  }
  if (linux) {
    return null;
  }
  const dot = name.indexOf('.');
  return RESERVED.test((dot < 0 ? name : name.slice(0, dot)).trimEnd()) ? 'reserved' : null;
}
