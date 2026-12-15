/**
 * Templates' versions, ordered as the panel orders them (GameTemplate.CompareVersions): major, minor and patch as numbers,
 * a prerelease before its release, and prereleases by SemVer's rules.
 */
export function compareTemplateVersions(left: string, right: string): number {
  const [leftNumbers, leftPre] = split(left);
  const [rightNumbers, rightPre] = split(right);
  for (let i = 0; i < 3; i++) {
    const compared = (leftNumbers[i] ?? 0) - (rightNumbers[i] ?? 0);
    if (compared !== 0) {
      return Math.sign(compared);
    }
  }
  if (leftPre === null || rightPre === null) {
    return leftPre === rightPre ? 0 : leftPre === null ? 1 : -1;
  }
  return comparePreReleases(leftPre, rightPre);
}

/** The newest version of each game (templates of one key): older ones stay for the servers made from them. */
export function newestOfEachGame<T extends { key: string; version: string }>(templates: readonly T[]): T[] {
  const newest = new Map<string, T>();
  for (const template of templates) {
    const kept = newest.get(template.key);
    if (!kept || compareTemplateVersions(template.version, kept.version) > 0) {
      newest.set(template.key, template);
    }
  }
  return templates.filter((template) => newest.get(template.key) === template);
}

/**
 * The version of a game a server is made from: the newest by semantic order that runs on `platform` (a node's, or any
 * version when no node is chosen yet). Undefined when none runs there.
 */
export function newestFor<T extends { version: string; platforms: readonly string[] }>(
  versions: readonly T[],
  platform?: string,
): T | undefined {
  let newest: T | undefined;
  for (const version of versions) {
    if (
      (platform === undefined || runsOn(version, platform)) &&
      (!newest || compareTemplateVersions(version.version, newest.version) > 0)
    ) {
      newest = version;
    }
  }
  return newest;
}

// Build metadata (+...) does not order.
function split(version: string): [number[], string | null] {
  const withoutBuild = version.split('+')[0] ?? '';
  const dash = withoutBuild.indexOf('-');
  const core = dash === -1 ? withoutBuild : withoutBuild.slice(0, dash);
  return [
    core.split('.').map((part) => Number.parseInt(part, 10) || 0),
    dash === -1 ? null : withoutBuild.slice(dash + 1),
  ];
}

// SemVer: identifier by identifier, numeric ones as numbers and before alphanumeric ones, then the longer list.
function comparePreReleases(left: string, right: string): number {
  const leftParts = left.split('.');
  const rightParts = right.split('.');
  for (let i = 0; i < leftParts.length && i < rightParts.length; i++) {
    const a = leftParts[i] ?? '';
    const b = rightParts[i] ?? '';
    const aNumeric = /^\d+$/.test(a);
    const bNumeric = /^\d+$/.test(b);
    const compared =
      aNumeric && bNumeric
        ? Math.sign(Number(a) - Number(b))
        : aNumeric
          ? -1
          : bNumeric
            ? 1
            : a < b
              ? -1
              : a > b
                ? 1
                : 0;
    if (compared !== 0) {
      return compared;
    }
  }
  return Math.sign(leftParts.length - rightParts.length);
}

/** Whether a template's game runs on a node's platform (`windows-x64`, `linux-x64`): its agent starts only those. */
export function runsOn(template: { platforms: readonly string[] }, platform: string): boolean {
  return template.platforms.includes(platform);
}
