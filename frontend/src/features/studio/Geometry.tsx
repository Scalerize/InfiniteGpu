import { useRef, useEffect, useState } from "react";
import * as THREE from "three";
import { PLYLoader } from "three/examples/jsm/loaders/PLYLoader.js";
import { OrbitControls } from "three/examples/jsm/controls/OrbitControls.js";

export default function Geometry({ url }: { url: string }) {
  const ref = useRef<HTMLCanvasElement>(null);
  const [failed, set] = useState(false);
  useEffect(() => {
    const canvas = ref.current!;
    const abort = new AbortController();
    let release = () => {};
    (async () => {
      const res = await fetch(url, { signal: abort.signal, credentials: "omit" });
      if (!res.ok) throw new Error();
      const bytes = await res.arrayBuffer();
      if (abort.signal.aborted) return;
      const geometry = new PLYLoader().parse(bytes);
      geometry.center();
      geometry.computeBoundingSphere();
      const scale = 1 / (geometry.boundingSphere?.radius || 1);
      const scene = new THREE.Scene();
      const camera = new THREE.PerspectiveCamera(45, 1.5, 0.01, 100);
      camera.position.z = 3;
      const renderer = new THREE.WebGLRenderer({ canvas, antialias: true });
      renderer.setSize(600, 400, false);
      const controls = new OrbitControls(camera, canvas);
      const vertexColors = !!geometry.getAttribute("color");
      const item = geometry.index
        ? new THREE.Mesh(
            geometry,
            new THREE.MeshStandardMaterial({ vertexColors, flatShading: true, side: THREE.DoubleSide }),
          )
        : new THREE.Points(geometry, new THREE.PointsMaterial({ vertexColors, size: 0.01 }));
      item.scale.setScalar(scale);
      scene.add(item, new THREE.HemisphereLight(0xffffff, 0x8888ff, 2));
      const render = () => renderer.render(scene, camera);
      controls.addEventListener("change", render);
      render();
      release = () => {
        controls.dispose();
        renderer.dispose();
        geometry.dispose();
        item.material.dispose();
      };
    })().catch(() => {
      if (!abort.signal.aborted) set(true);
    });
    return () => {
      abort.abort();
      release();
    };
  }, [url]);
  return failed ? (
    <p>Preview unavailable. Download the 3D file below.</p>
  ) : (
    <canvas ref={ref} aria-label="Interactive 3D preview" className="w-full max-w-xl rounded-lg" />
  );
}
