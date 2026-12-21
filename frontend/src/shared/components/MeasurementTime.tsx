export function MeasurementTime({ value }: { value?: string | null }) {
  const instant = typeof value === "string" ? new Date(value) : undefined;
  if (!instant || Number.isNaN(instant.getTime())) return <>Measurement time unavailable</>;
  return <time dateTime={instant.toISOString()} title={instant.toISOString()}>
    {instant.toLocaleString(undefined, { dateStyle: "medium", timeStyle: "medium" })}
  </time>;
}
