import { readdir, writeFile } from "node:fs/promises";
import path from "node:path";

const folder = process.env.IG_SCREENSHOTS || path.resolve("../output/playwright");
const pictures = new Set((await readdir(folder)).filter(f => /^[a-z0-9-]+\.png$/.test(f)));
const groups = [
  ["Mise à jour Windows", {
    "download-native": "Téléchargement", "download-start": "Nouvelle version",
    "download-checking": "Vérification du manifeste", "download-error": "Signature refusée",
    "download-ready": "Installation disponible", "download-busy": "Ordinateur occupé",
    "download-legacy": "Ancienne version", "download-before-login": "Mise à jour avant connexion",
  }],
  ["Accueil et partage", {
    dashboard: "Partage désactivé", home: "Matériel et connexion", consent: "Partage direct actif",
    "sharing-error": "Partage indisponible", "legacy-metrics": "Mesures manquantes", tasks: "Tâches du fournisseur",
    menu: "Compte", themes: "Apparence", "mobile-menu": "Navigation sur petit écran",
  }],
  ["Requêtes et modèles de langage", {
    history: "Historique", model: "Source du modèle", "model-hf": "Modèle Hugging Face", "prompt": "Prompt et exécution",
    preview: "Répartition des couches", progress: "Génération en cours", inference: "Texte généré",
    timeline: "Journal d’un appareil", "lora-input": "Jeu de données", "lora-preview": "Devis et plan d’entraînement LoRA",
    "lora-receipt": "Étapes facturées",
    adapter: "Adaptateur LoRA", "save-native": "Enregistrement local", "stop-task": "Arrêt d’une tâche",
  }],
  ["Modèles ONNX", {
    "onnx-api": "Entrées par API", pipeline: "Répartition du graphe", "onnx-output": "Sortie du graphe",
    "combined-results": "Résultats regroupés", combined: "Sorties sur petit écran",
    "training-model": "Modèle, optimiseur et point de reprise", "training-input": "Lot de données",
    "training-target": "Cibles", "training-quote": "Devis d’entraînement", "training-results": "Pertes et synchronisation",
  }],
  ["Compte et accès API", {
    login: "Connexion", register: "Inscription", forgot: "Récupération du compte",
    reset: "Nouveau mot de passe", "reset-invalid": "Lien incomplet", profile: "Profil",
    "reset-browser": "Mot de passe réinitialisé dans le navigateur",
    "api-key": "Clé d’API copiée", "profile-error": "Erreur de sauvegarde",
  }],
  ["Paiements simulés", {
    finance: "Solde et historique", topup: "Alimentation du compte", country: "Compte Stripe",
    withdraw: "Retrait",
  }],
  ["Validation et reprise après erreur", {
    "login-error": "Connexion", "register-error": "Inscription", "forgot-error": "Demande de lien",
    "reset-error": "Mot de passe", "api-key-error": "Presse-papiers indisponible",
    "prompt-error": "Texte manquant", "model-error": "Révision du modèle", "batch-error": "Taille du lot",
    "quote-expired": "Devis expiré pendant l’envoi",
    "save-error": "Fichier déjà présent", "finance-error": "Solde indisponible",
    "card-error": "Carte incorrecte", "country-error": "Vérification Stripe",
  }],
  ["Site public", {
    landing: "Page d’accueil", "landing-network": "Activité du réseau", "landing-download": "Windows",
    "landing-price": "Tarifs", "landing-contact": "Contact", documentation: "API publique",
    "docs-chat": "Chat", "docs-completion": "Complétion", "docs-onnx": "Inférence ONNX",
    "docs-files": "Fichiers", "not-found": "Page introuvable", "stripe-return": "Retour Stripe",
  }],
];
const formats = [["", "Standard"], ["-dark", "Sombre"], ["-mobile", "Compact"], ["-narrow", "Étroit"]];
let count = 0;
const sections = groups.map(([name, images], index) => {
  const links = Object.entries(images).flatMap(([key, title]) => formats.flatMap(([variant, size]) => {
    const file = key + variant + ".png";
    if (!pictures.has(file)) return [];
    count++;
    return ['<a class="item" href="' + file + '" data-view="' + (variant || "wide") + '"><img alt="" loading="lazy" src="' + file + '"><span>' + title + '<small>' + size + '</small></span></a>'];
  }));
  return links.length ? { name, id: "group-" + index, links } : null;
}).filter(Boolean);
const html = `<!doctype html>
<html lang="fr"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>InfiniteGPU · Revue des écrans</title>
<style>
*{box-sizing:border-box}body{margin:0;color:#101930;background:#f1f5f9;font:16px/1.5 "Segoe UI",sans-serif}main,header{width:min(1360px,100%);margin:auto;padding:1.75rem clamp(1rem,3vw,3rem)}header{padding-bottom:0}h1{font-size:clamp(1.7rem,4vw,2.4rem);line-height:1.2;margin:.75rem 0}p{color:#46556e;margin:.5rem 0;max-width:70ch}b{color:#4f46e5}h2{font-size:1.3rem}a{color:#4338ca;text-decoration:none}a:hover{text-decoration:underline}nav{display:flex;flex-wrap:wrap;gap:.45rem 1rem;margin:1.25rem 0}nav a{font-size:.92rem;font-weight:600}section{margin-bottom:3rem;scroll-margin-top:1rem}.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,350px),1fr));gap:1.25rem}.item{border-radius:1rem;overflow:hidden;border:1px solid #dce5ef;box-shadow:0 2px 6px #0f172a08;background:white;color:#101930;transition:border-color .15s}.item:hover,.item:focus-visible{border-color:#6366f1}.item img{display:block;width:100%;height:258px;object-fit:contain;background:#e2e8f0}.item span{display:flex;gap:.6rem;align-items:center;justify-content:space-between;font-size:.95rem;font-weight:600;padding:1rem}.item small{font-weight:500;color:#475569}dialog{border:none;background:none;max-height:99dvh;max-width:98vw;overflow:visible;padding:0}dialog::backdrop{background:#020617df}dialog img{max-height:85dvh;max-width:96vw;display:block;margin:auto}dialog div{display:flex;gap:.6rem;justify-content:center;align-items:center;margin-top:1rem;color:#fff}button{background:#fff;border:1px solid #d2dbe9;color:#303b50;padding:.5rem .75rem;border-radius:.6rem;font:inherit;cursor:pointer}button[aria-pressed=true]{background:#4f46e5;color:#fff;border-color:#4f46e5}#filters{display:flex;flex-wrap:wrap;gap:.6rem}.item[hidden]{display:none}
</style></head>
<body><header><b>InfiniteGPU · 1.1</b>
<h1>Revue des écrans</h1><p>${count} captures dans Edge, en environnement local. Les comptes, paiements et données visibles sont simulés. Sélectionnez une image pour l’agrandir et utilisez les flèches pour naviguer.</p>
<nav>${sections.map(s => '<a href="#'+s.id+'">'+s.name+'</a>').join("")}</nav>
<div id="filters"><button aria-pressed="true" data-filter="all">Tous</button>${formats.map(([v,t]) => '<button data-filter="'+(v||"wide")+'" aria-pressed="false">'+t+'</button>').join("")}</div></header>
<main>${sections.map(s => '<section id="'+s.id+'"><h2>'+s.name+'</h2><div class="grid">'+s.links.join("")+'</div></section>').join("")}</main>
<dialog aria-label="Capture agrandie"><img alt=""><div><button id="prev" aria-label="Précédente">←</button><span></span><button id="next" aria-label="Suivante">→</button><button id="close">Fermer</button></div></dialog>
<script>
const all = Array.from(document.querySelectorAll('.item')), modal = document.querySelector("dialog");
let visible = all, index = 0;
function show(position) {
  index=(position+visible.length)%visible.length;
  const item=visible[index], label=item.innerText.replace(/\\n/g," · ");
  modal.querySelector("img").src=item.href;
  modal.querySelector("img").alt=label;
  modal.querySelector("span").textContent=label;
  if(!modal.open)modal.showModal();
}
all.forEach(a=>a.onclick=e=>{if(!e.ctrlKey&&!e.metaKey){e.preventDefault();show(visible.indexOf(a))}});
document.querySelectorAll("[data-filter]").forEach(b=>b.onclick=()=>{
  const filter=b.dataset.filter;
  document.querySelectorAll("[data-filter]").forEach(t=>t.setAttribute("aria-pressed",t===b));
  all.forEach(item=>item.hidden=filter!=="all"&&item.dataset.view!==filter);
  document.querySelectorAll("section").forEach(s=>s.hidden=!s.querySelector(".item:not([hidden])"));
  visible=all.filter(a=>!a.hidden);
});
modal.querySelector("#close").onclick=()=>modal.close();
modal.querySelector("#prev").onclick=()=>show(index-1);
modal.querySelector("#next").onclick=()=>show(index+1);
modal.onkeydown=e=>{if(e.key==="ArrowLeft")show(index-1);if(e.key==="ArrowRight")show(index+1)};
</script></body></html>`;
await writeFile(path.join(folder, "flows.html"), html);
console.log("Gallery includes", count, "screens");
