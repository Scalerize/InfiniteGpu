import { LoadingText } from "../../shared/components/LoadingText";
import { ProgressBar } from "../../shared/components/ProgressBar";
import { lazy, Suspense, useState } from "react";
import Markdown from "react-markdown";
import remarkGfm from "remark-gfm";
import { Check, Copy, Download, Image as ImageIcon } from "lucide-react";
import { iconAction } from "../access/presentation";
import type { Inputs, Media } from "./api";

const Geometry = lazy(() => import("./Geometry"));
export function Preview({ url, format, imageIcon }: { url: string; format: string; imageIcon?: boolean }) {
  if (/^(png|jpe?g|webp|gif)$/i.test(format))
    return (
      <a target="_blank" rel="noreferrer" href={url} aria-label={imageIcon ? "Open full image" : undefined}>
        {imageIcon ? (
          <ImageIcon size={15} aria-hidden />
        ) : (
          <img alt="Open full image" className="max-h-[28rem] rounded-xl object-contain" src={url} />
        )}
      </a>
    );
  if (/^(wav|mp3|flac|ogg|m4a)$/i.test(format))
    return <audio controls preload="metadata" className="max-w-full" src={url} />;
  if (/^(mp4|mov|webm|mkv|avi)$/i.test(format))
    return <video controls preload="metadata" className="max-h-[28rem] rounded-xl" src={url} />;
  if (format === "ply")
    return (
      <Suspense fallback={<LoadingText>Loading 3D preview…</LoadingText>}>
        <Geometry url={url} />
      </Suspense>
    );
  return <span className="text-sm">{format.toUpperCase()} file</span>;
}

function save(text: string, name: string) {
  const a = document.createElement("a");
  a.href = URL.createObjectURL(new Blob([text], { type: "text/plain" }));
  a.download = name;
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}
function CopyText({ text }: { text: string }) {
  const [label, set] = useState("Copy");
  return (
    <button
      type="button"
      className={iconAction}
      title={label}
      aria-label={label}
      onClick={() =>
        navigator.clipboard
          ? navigator.clipboard.writeText(text).then(() => set("Copied"), () => set("Copy failed"))
          : set("Copy failed")
      }
    >
      {label === "Copied" ? <Check size={14} aria-hidden /> : <Copy size={14} aria-hidden />}
    </button>
  );
}
function object(v: unknown): v is Inputs {
  return !!v && typeof v === "object" && !Array.isArray(v);
}

function Structure({ value, image }: { value: unknown; image?: string }) {
  const [size, resize] = useState([0, 0]);
  const rows = Array.isArray(value)
    ? value
    : object(value) && Array.isArray(value.labels) && Array.isArray(value.scores)
      ? value.labels.map((label, i) => ({ label, score: (value.scores as unknown[])[i] }))
      : [value];
  const points = rows
    .filter(object)
    .filter((r) => typeof r.x === "number" && typeof r.y === "number")
    .slice(0, 500);
  if (image && points.length)
    return (
      <div className="relative inline-block max-w-full">
        <img
          alt="Keypoints"
          src={image}
          className="max-h-96"
          onLoad={(e) => resize([e.currentTarget.naturalWidth, e.currentTarget.naturalHeight])}
        />
        {size[0] > 0 &&
          points.map((point, i) => (
            <span
              key={i}
              title={String(point.label ?? i)}
              className="absolute size-2 -translate-1/2 rounded-full bg-amber-400 ring-1 ring-black"
              style={{ left: (Number(point.x) / size[0]) * 100 + "%", top: (Number(point.y) / size[1]) * 100 + "%" }}
            />
          ))}
      </div>
    );
  const scored = rows
    .filter(object)
    .filter((r) => typeof r.score === "number")
    .slice(0, 100);
  if (scored.length)
    return (
      <>
        {image && scored.some((r) => object(r.box)) && (
          <div className="relative inline-block max-w-full">
            <img
              src={image}
              alt="Detected objects"
              className="max-h-96"
              onLoad={(e) => resize([e.currentTarget.naturalWidth, e.currentTarget.naturalHeight])}
            />
            {size[0] > 0 &&
              scored.map(
                ({ box, label }, i) =>
                  object(box) && (
                    <div
                      key={i}
                      className="absolute border-2 border-amber-400"
                      style={{
                        left: (Number(box.xmin) / size[0]) * 100 + "%",
                        top: (Number(box.ymin) / size[1]) * 100 + "%",
                        width: ((Number(box.xmax) - Number(box.xmin)) / size[0]) * 100 + "%",
                        height: ((Number(box.ymax) - Number(box.ymin)) / size[1]) * 100 + "%",
                      }}
                    >
                      <span className="bg-amber-400 px-1 text-xs text-black">{String(label)}</span>
                    </div>
                  ),
              )}
          </div>
        )}
        {scored.map((r, i) => (
          <div key={i} className="my-2 flex items-center gap-3 text-sm">
            <span className="flex-1">
              {String(r.answer ?? r.label ?? r.sequence ?? r.word ?? "Similarity")} {String(r.entity ?? "")}
            </span>
            <ProgressBar label="Score" className="h-1.5 w-1/3" value={Number(r.score) * 100} />
            {(Number(r.score) * 100).toFixed(1)}%
          </div>
        ))}
      </>
    );
  if (rows.length && rows.every((v) => typeof v === "number")) {
    const samples = rows.slice(0, 512) as number[],
      low = Math.min(...samples),
      range = Math.max(...samples) - low || 1;
    return (
      <>
        <p>
          {rows.length} values · preview of {samples.length}
        </p>
        <svg className="w-full text-indigo-500" viewBox="0 0 500 110">
          <polyline
            stroke="currentColor"
            fill="none"
            points={samples
              .map((n, i) => [(i * 500) / Math.max(1, samples.length - 1), 105 - ((n - low) * 100) / range].join(","))
              .join(" ")}
          />
        </svg>
      </>
    );
  }
  if (rows.length && rows.every((v) => object(v) || Array.isArray(v))) {
    const keys = Object.keys(rows[0]).slice(0, 16);
    return (
      <div className="max-h-72 overflow-auto">
        <table className="text-left text-sm">
          <thead>
            <tr>
              {keys.map((k) => (
                <th className="p-2" key={k}>
                  {k}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.slice(0, 100).map((row, i) => (
              <tr key={i}>
                {keys.map((k) => (
                  <td className="border-b border-slate-200 p-2" key={k}>
                    {JSON.stringify((row as Inputs)[k])?.slice(0, 256)}
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    );
  }
  return <pre className="overflow-auto">{JSON.stringify(value)?.slice(0, 2000)}</pre>;
}

export function TextActions({ text, name }: { text: string; name: string }) {
  return (
    <>
      <CopyText text={text} />
      <button
        className={iconAction}
        title="Download text"
        aria-label="Download text"
        onClick={() => save(text, name + ".txt")}
      >
        <Download size={15} />
      </button>
    </>
  );
}

export function Output({
  value,
  name,
  image,
  pipeline,
  onUseFile,
  fileOutput,
  canCopy,
  separateActions,
}: {
  canCopy: boolean;
  separateActions?: boolean;
  fileOutput: boolean;
  value: unknown;
  name: string;
  image?: string;
  pipeline?: string;
  onUseFile?: (media: Media) => void;
}) {
  const [opacity, set] = useState(60);
  if (
    fileOutput &&
    object(value) &&
    typeof value.url === "string" &&
    typeof value.format === "string" &&
    /^https?:\/\//i.test(value.url)
  ) {
    const media = { name, url: value.url, format: value.format };
    return (
      <div className="space-y-2">
        {image && /segmentation|depth-estimation|image-to-image/.test(pipeline ?? "") ? (
          <>
            <div className="relative inline-block">
              <img src={image} alt="Original" className="max-h-96" />
              <img
                src={media.url}
                alt="Result"
                className="absolute inset-0 h-full w-full"
                style={{ opacity: opacity / 100 }}
              />
            </div>
            <label className="block text-xs">
              Result opacity{" "}
              <input type="range" min={0} max={100} value={opacity} onChange={(e) => set(+e.target.value)} />
            </label>
          </>
        ) : (
          <Preview {...media} />
        )}
        <a className={iconAction} href={media.url} target="_blank" rel="noreferrer" download>
          <Download size={15} />
          Download {media.format}
        </a>
        {onUseFile && (
          <button className={iconAction} onClick={() => onUseFile(media)}>
            Use as input
          </button>
        )}
      </div>
    );
  }
  const text = typeof value === "string" ? value : JSON.stringify(value, null, 2);
  return (
    <div className="min-w-0 space-y-3 text-[15px] leading-7 break-words [overflow-wrap:anywhere] [&_pre]:overflow-auto [&_pre]:rounded-lg [&_pre]:bg-slate-100 [&_pre]:p-3 [&_pre]:text-sm dark:[&_pre]:bg-slate-800 [&_ul]:list-disc [&_ol]:list-decimal [&_li]:ml-6 [&_h2]:font-semibold [&_a]:underline [&_td]:p-2">
      {typeof value === "string" ? (
        <Markdown
          remarkPlugins={[remarkGfm]}
          skipHtml
          components={{
            img: () => null,
            a: ({ href, children }) => href && /^https?:\/\//i.test(href) ? (
              <a target="_blank" rel="noopener noreferrer" href={href}>
                {children}
              </a>
            ) : <>{children}</>,
            code: ({ children, className }) => (
              <code className={className}>
                {children}
                {canCopy && String(children).includes("\n") && <CopyText text={String(children)} />}
              </code>
            ),
          }}
        >
          {text}
        </Markdown>
      ) : (
        <>
          <Structure value={value} image={image} />
          <details>
            <summary className="cursor-pointer text-xs">View data</summary>
            <pre className="max-h-60">{text.slice(0, 50000)}</pre>
          </details>
        </>
      )}
      {!separateActions && (
        <div>
          {canCopy && <CopyText text={text} />}
          <button
            className={iconAction}
            onClick={() => save(text, name + (typeof value === "string" ? ".txt" : ".json"))}
          >
            <Download size={14} />
            Download
          </button>
        </div>
      )}
    </div>
  );
}
