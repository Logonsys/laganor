import { describe, expect, it } from 'vitest';
import { heartbeatDirty, heartbeatFormIssues, heartbeatFormOf, heartbeatIntervalChoices, heartbeatIntervalText, heartbeatSettingsOf, heartbeatState, type HeartbeatKit } from './heartbeat';

const kit: HeartbeatKit = {
  t: (key, values) => (values === undefined ? key : `${key}:${JSON.stringify(values)}`),
  plural: (key, count) => `${key}:${count}`
};
const saved = { enabled: true, intervalMinutes: 5, allowHttp: false, withholdOnAlarm: true };

describe('heartbeat form', () => {
  it('starts from the stored settings and never carries the address', () => {
    const form = heartbeatFormOf(saved);
    expect(form).toEqual({ ...saved, address: '' });
    expect(heartbeatSettingsOf({ ...form, address: 'https:' + '/' + '/monitor.example/ping/abc' })).toEqual(saved);
    expect(heartbeatFormOf({})).toEqual({ enabled: false, intervalMinutes: 5, allowHttp: false, withholdOnAlarm: false, address: '' });
  });

  it('is changed by a typed address or a different setting only', () => {
    const form = heartbeatFormOf(saved);
    expect(heartbeatDirty(form, saved)).toBe(false);
    expect(heartbeatDirty({ ...form, address: ' x ' }, saved)).toBe(true);
    expect(heartbeatDirty({ ...form, intervalMinutes: 10 }, saved)).toBe(true);
  });

  it('asks for an address before it can be switched on and refuses an unencrypted one unless allowed', () => {
    const form = heartbeatFormOf(saved);
    const plain = ['http:', '', 'monitor.example', 'ping'].join('/');
    const secure = ['https:', '', 'monitor.example', 'ping'].join('/');
    expect(heartbeatFormIssues(form, true, kit)).toEqual([]);
    expect(heartbeatFormIssues(form, false, kit)).toEqual([{ field: 'address', text: 'heartbeat.issue.addressRequired' }]);
    expect(heartbeatFormIssues({ ...form, enabled: false }, false, kit)).toEqual([]);
    expect(heartbeatFormIssues({ ...form, address: secure }, false, kit)).toEqual([]);
    expect(heartbeatFormIssues({ ...form, address: 'monitor.example' }, true, kit)).toEqual([{ field: 'address', text: 'heartbeat.issue.addressInvalid' }]);
    expect(heartbeatFormIssues({ ...form, address: plain }, true, kit)).toEqual([{ field: 'address', text: 'heartbeat.issue.addressInsecure' }]);
    expect(heartbeatFormIssues({ ...form, address: plain, allowHttp: true }, true, kit)).toEqual([]);
  });

  it('keeps an interval that is not one of the offered choices', () => {
    expect(heartbeatIntervalChoices(5)).toEqual([1, 5, 10, 15, 30, 60]);
    expect(heartbeatIntervalChoices(45)).toEqual([1, 5, 10, 15, 30, 45, 60]);
    expect(heartbeatIntervalText(1, kit)).toBe('heartbeat.interval.minutes:1');
    expect(heartbeatIntervalText(15, kit)).toBe('heartbeat.interval.minutes:15');
    expect(heartbeatIntervalText(60, kit)).toBe('heartbeat.interval.hours:1');
    expect(heartbeatIntervalText(90, kit)).toBe('heartbeat.interval.minutes:90');
  });
});

describe('heartbeat state', () => {
  it('names every state and colours only the exceptions', () => {
    expect(heartbeatState({ state: 'disabled', addressSet: false }, kit)).toEqual({ text: 'heartbeat.state.disabled', tone: 'none' });
    expect(heartbeatState({ state: 'not-configured', addressSet: false }, kit).tone).toBe('warn');
    expect(heartbeatState({ state: 'not-sent-yet', addressSet: true }, kit)).toEqual({ text: 'heartbeat.state.notSentYet', tone: 'none' });
    expect(heartbeatState({ state: 'sent', addressSet: true }, kit).tone).toBe('none');
    expect(heartbeatState({ state: 'withheld', addressSet: true, openAlarms: 2 }, kit)).toEqual({ text: 'heartbeat.state.withheld:2', tone: 'warn' });
    expect(heartbeatState({ state: 'failed', addressSet: true, errorCode: 'notify.rejected', message: 'The receiver refused the message.' }, kit)).toEqual({
      text: 'heartbeat.state.failed:{"reason":"The receiver refused the message."}',
      tone: 'bad'
    });
  });
});
