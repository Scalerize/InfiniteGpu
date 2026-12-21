/** New jobs can push the previous page boundary into the next page. Keep the freshest copy. */
export function flattenPages<T extends { id: string }>(result: { pages: T[][] }): T[] {
  const seen = new Set<string>();
  const items = [];
  for (const page of result.pages) {
    for (const item of page) {
      if (seen.has(item.id)) continue;
      seen.add(item.id);
      items.push(item);
    }
  }
  return items;
}
