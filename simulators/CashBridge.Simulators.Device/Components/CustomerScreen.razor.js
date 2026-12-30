// Screen readers start reading a new screen from its heading. Somebody who is using the panel keeps the focus there.
export function focusHeading(screen) {
  if (!document.activeElement?.closest('.panel')) {
    screen?.querySelector('h1')?.focus();
  }
}
