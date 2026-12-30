const digitsOf = field => field?.querySelectorAll('.rz-security-code-input') ?? [];

// The Radzen component has no parameters for these attributes. Without them a phone opens the keyboard with letters
// and the browser offers a code from a text message.
export function prepare(field) {
  const digits = digitsOf(field);
  for (const digit of digits) {
    digit.inputMode = 'numeric';
    digit.autocomplete = 'off';
  }

  digits[0]?.focus();
}

// Radzen writes a space into an empty field, and a password field shows it as a dot, as if a digit was there.
export function clearEmpty(field) {
  for (const digit of digitsOf(field)) {
    if (digit.value === ' ') {
      digit.value = '';
    }
  }
}
