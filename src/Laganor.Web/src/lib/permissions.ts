import type { Role } from './api/types';

const rank: Record<Role, number> = { viewer: 1, operator: 2, administrator: 3 };

export type Policy = 'read' | 'operate' | 'administer';

const required: Record<Policy, number> = { read: 1, operate: 2, administer: 3 };

export function allows(role: Role | null | undefined, policy: Policy): boolean {
  return role !== null && role !== undefined && rank[role] >= required[policy];
}

export const canReadInventory = (role: Role | null | undefined): boolean => allows(role, 'read');
export const canReadKeys = (role: Role | null | undefined): boolean => allows(role, 'administer');
export const canReadAudit = (role: Role | null | undefined): boolean => allows(role, 'operate');
export const canReadSystem = (role: Role | null | undefined): boolean => allows(role, 'read');
