import type { StorageKind } from '../../lib/api/types';

export const s3Kind: StorageKind = {
  kind: 's3',
  capabilities: { atomicPublish: true, supportsImmutability: true, maxObjectSizeBytes: null, stronglyConsistentListing: true, supportsRangedReads: true, reportsChecksum: false, checksumAlgorithm: null },
  settings: [],
  secretNames: ['secret-access-key', 'session-token'],
  description: {
    displayName: 'S3 compatible',
    displayOrder: 20,
    fields: [
      { name: 'endpoint', kind: 'url', label: 'Endpoint', hint: null, required: false, default: null, choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false },
      { name: 'region', kind: 'text', label: 'Region', hint: null, required: false, default: 'us-east-1', choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false },
      { name: 'bucket', kind: 'text', label: 'Bucket', hint: null, required: true, default: null, choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false },
      { name: 'secret-access-key', kind: 'secret', label: 'Secret access key', hint: null, required: true, default: null, choices: [], monospace: true, advanced: false, visibleWhen: null, secret: true },
      { name: 'verifyTls', kind: 'switch', label: 'Verify the server certificate', hint: null, required: false, default: 'true', choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false },
      { name: 'forcePathStyle', kind: 'switch', label: 'Path-style addresses', hint: null, required: false, default: 'false', choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false }
    ],
    protection: {
      kind: 'object-lock',
      label: 'Lock every backup written here (S3 Object Lock)',
      modeSetting: 'objectLockMode',
      offMode: 'none',
      modes: [
        { value: 'compliance', label: 'Compliance', hint: 'Nobody can remove it.' },
        { value: 'governance', label: 'Governance', hint: 'Some can remove it.' }
      ],
      daysSetting: 'objectLockDays',
      maxDays: 36500,
      suggestedDays: [30, 14, 90, 365],
      text: null,
      alternative: null
    },
    transfer: {
      parallelUploadsSetting: 'uploadConcurrency',
      parallelUploadChoices: [4, 1, 8],
      defaultParallelUploads: 4,
      storageClassSetting: 'storageClass',
      storageClasses: [
        { value: '', label: 'Standard', hint: null },
        { value: 'STANDARD_IA', label: 'Standard-IA', hint: null }
      ]
    },
    verifiesHostKey: false,
    hasAccessPolicy: true
  }
};

export const folderKind: StorageKind = {
  ...s3Kind,
  kind: 'filesystem',
  secretNames: [],
  description: {
    ...s3Kind.description,
    displayName: 'Folder or network share',
    displayOrder: 10,
    fields: [
      { name: 'root', kind: 'path', label: 'Folder', hint: 'An absolute path.', required: true, default: null, choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false },
      { name: 'verifyReadBack', kind: 'switch', label: 'Read every backup back', hint: null, required: false, default: 'false', choices: [], monospace: true, advanced: false, visibleWhen: null, secret: false }
    ],
    protection: { kind: 'none', label: null, modeSetting: null, offMode: 'none', modes: [], daysSetting: null, maxDays: 0, suggestedDays: [], text: 'A folder cannot lock backups.', alternative: 'Use snapshots.' },
    transfer: { parallelUploadsSetting: null, parallelUploadChoices: [], defaultParallelUploads: null, storageClassSetting: null, storageClasses: [] }
  }
};
