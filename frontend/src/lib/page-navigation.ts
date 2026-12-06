/** Full-page (not client-side) navigation, behind an object so a test can observe it: jsdom cannot navigate. */
export const pageNavigation = {
  replace(url: string): void {
    window.location.replace(url)
  },
  reload(): void {
    window.location.reload()
  },
}
