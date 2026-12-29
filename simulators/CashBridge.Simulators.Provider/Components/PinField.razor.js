// The Radzen component has no parameters for these attributes. Without them a phone opens the keyboard with letters
// and the browser offers a code from a text message.
export function prepare(field) {
  const digits = field?.querySelectorAll('.rz-security-code-input') ?? [];
  for (const digit of digits) {
    digit.inputMode = 'numeric';
    digit.autocomplete = 'off';
  }

  digits[0]?.focus();
}
