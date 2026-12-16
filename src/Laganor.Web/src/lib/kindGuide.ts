import type { FieldValue } from './targetForm';

export interface KindGuide {
  key: string;
  steps: readonly number[];
  site: string;
  siteUrl: string;
  docsUrl: string;
}

export function webAddress(host: string, path = ''): string {
  return ['https:', '', host + path].join('/');
}

export function kindGuideFor(kind: string, values: Readonly<Record<string, FieldValue>>, language: string): KindGuide | null {
  if (kind !== 'google-drive') {
    return null;
  }
  const mode = values['account'] === 'shared-drive' ? 'shared-drive' : 'my-drive';
  return {
    key: `addTarget.guide.google-drive.${mode}`,
    steps: [1, 2, 3, 4],
    site: 'console.cloud.google.com',
    siteUrl: webAddress('console.cloud.google.com'),
    docsUrl: webAddress('laganor.com', `${language === 'tr' ? '/tr' : ''}/docs/storage-google-drive/`)
  };
}
