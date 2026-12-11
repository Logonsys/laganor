import type { StorageField } from './api/types';
import type { SecretChoice } from './secretSources';
import type { TargetForm } from './targetForm';

function externalReady(choice: SecretChoice | undefined): boolean {
  return choice?.mode === 'external' && choice.sourceId !== '' && choice.path.trim() !== '';
}

export function fieldsBeforeAccount(fields: readonly StorageField[]): StorageField[] {
  const index = fields.findIndex((field) => field.kind === 'authorization');
  return index < 0 ? [] : fields.slice(0, index);
}

export function missingFields(fields: readonly StorageField[], form: TargetForm, secretStored: (name: string) => boolean): StorageField[] {
  return fields.filter((field) => {
    if (!field.required || field.kind === 'authorization' || field.kind === 'host-key' || field.kind === 'switch' || field.kind === 'choice') {
      return false;
    }
    if (field.secret) {
      return (form.secrets[field.name] ?? '') === '' && !externalReady(form.choices[field.name]) && !secretStored(field.name);
    }
    const value = form.values[field.name];
    return typeof value !== 'string' || value.trim() === '';
  });
}
