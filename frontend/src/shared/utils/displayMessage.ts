/** Keep links, credential-bearing diagnostics and stack traces out of UI feedback. */
export function displayMessage(value: unknown, fallback: string) {
  const text = value instanceof Error ? value.message : value;
  if (typeof text !== "string" || text.length > 400 || !text.trim() ||
    /https?:|[?&](?:sig|se|token|access_token)=|\bbearer\b|<\/?[a-z][^>]*>|exception|^\s*[{[]|unexpected error occurred|failed to fetch|invalid response/i.test(text) ||
    /[\r\n]|[a-z]:\\|\b(?:pk|sk)[-_][\w-]{8,}|\beyJ[\w-]{8,}\.|(?:api[\s_-]?key|authorization|password|secret|token)\s*[:=]/i.test(text))
    return fallback;
  return text.trim();
}
