// Keep this list in sync with ArtifactReference.DownloadExtension in the shared contracts.
const blocked = new Set((
  "ade adp apk app application appx appxbundle asp aspx bas bat chm cmd com cpl crt diagcab dll drv " +
  "exe gadget hlp hta htm html inf ins isp jar jnlp js jse lnk mad maf mag mam maq " +
  "mar mas mau mav maw mda mdb mde mdt mdw mdz mht mhtml mjs msc msh msh1 msh1xml msh2 " +
  "msh2xml mshxml msi msix msixbundle msp mst ocx ops pcd pif pl prf prg ps1 ps1xml ps2 ps2xml psc1 " +
  "psc2 psd1 psm1 py pyw reg rdp scf scr sct sh shb shs sys url vb vbe vbs vhd " +
  "vhdx vsmacros vsw webpnp website ws wsc wsf wsh xaml xbap xhtml xla xlam xll"
).split(" "));

export function downloadExtension(format: string) {
  const extension = format.toLowerCase();
  return /^[a-z0-9]{1,16}$/.test(extension) && !blocked.has(extension) ? extension : "bin";
}
