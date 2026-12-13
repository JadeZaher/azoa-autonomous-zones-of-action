# Application surfaces

## Theme

`globals.css` owns semantic OKLCH tokens. Light surfaces use a deeper orange primary with pale text; dark surfaces use a lighter orange primary with ink text. Primary also appears as small link/status text, so button foregrounds and surrounding backgrounds must be considered together. The previous dark primary/pale foreground pair was approximately 4.03:1; the revised dark primary/ink pair is approximately 7.11:1, and the light primary/pale pair approximately 6.18:1. These are palette calculations, not a browser accessibility verdict.

`.azoa-light-surface` resets the complete light token set inside a dark document. The operator login deliberately uses paper surfaces, so it must apply this class and `text-foreground`; hard-coded paper backgrounds with inherited dark-theme pale label text are unreadable. The public landing chrome has its own paper/ink CSS and a darker accent, documented beside that component. Automated axe reruns and visual review remain required after palette changes.

## Tester downloads

`/downloads` lists the builds in `src/content/tester-downloads.ts`; `/downloads/<id>` answers 302 to a 5-minute SigV4 presigned GET (`src/lib/downloads/presign.ts`) for that entry's fixed object key. The path segment is only a lookup into the manifest, so unknown ids are 404 and no request value ever reaches the key. The Railway bucket `azoa-downloads` stays private; `DOWNLOADS_BUCKET`, `DOWNLOADS_S3_ENDPOINT`, `DOWNLOADS_S3_REGION`, `DOWNLOADS_S3_ACCESS_KEY_ID` and `DOWNLOADS_S3_SECRET_ACCESS_KEY` are Railway reference variables (`${{azoa-downloads.*}}`) on azoa-frontend. Without them the route answers 503. To publish a build: upload under `releases/<tag>/`, then add the entry with its size and SHA-256.
