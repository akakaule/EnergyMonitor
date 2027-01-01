// @vitest-environment jsdom
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { api, type PropertySummary, type RoomSensorStatus } from './api';
import { PropertyDetail } from './PropertyDetail';

const property: PropertySummary = {
  id: 'sommerhus', name: 'Sommerhus', monitoringEnabled: true, hasMeteringPoint: true, meteringPoint: '…0028',
  status: 'Normal', statusLabel: 'Normal', hasBaseline: true, latestComplete: null,
  baseline: null, deviationKWh: null, deviationPercent: null, sum7: null, sum30: null,
  pendingDays: [], isStale: false, dataAgeHours: null, lastSuccessfulSyncUtc: null, openAlerts: 0, sparkline: [],
  roomSensorId: 'e4b063f0a1b2',
};

const status: RoomSensorStatus = {
  configured: true, lastSuccessAtUtc: '2026-11-08T07:00:00Z', lastAttemptAtUtc: '2026-11-08T07:00:00Z', lastError: null, intervalMinutes: 15,
  sensors: [{ id: 'e4b063f0a1b2', propertyId: 'sommerhus', name: 'Stue', temperature: 9.8, humidity: 71, battery: 87, measuredAtUtc: '2026-11-07T07:00:00Z' }],
};

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-11-08T07:05:00Z') });
  vi.spyOn(api, 'features').mockResolvedValue({ pricing: false, mcp: false, heatpump: false, roomSensor: true });
  vi.spyOn(api, 'properties').mockResolvedValue([property, { ...property, id: 'hus', name: 'Hus', roomSensorId: null }]);
  vi.spyOn(api, 'daily').mockResolvedValue({ resolution: 'day', median: null, completeDays: 0, items: [] });
  vi.spyOn(api, 'propertyAlerts').mockResolvedValue([]);
  vi.spyOn(api, 'roomSensors').mockResolvedValue(status);
  vi.spyOn(api, 'roomSensorHistory').mockResolvedValue({
    temperature: [{ time: '2026-11-07T05:00:00Z', value: 10.4 }, { time: '2026-11-07T07:00:00Z', value: 9.8 }],
    humidity: [{ time: '2026-11-07T05:00:00Z', value: 69 }, { time: '2026-11-07T07:00:00Z', value: 71 }],
  });
});

afterEach(() => {
  vi.useRealTimers();
  cleanup();
  vi.restoreAllMocks();
});

describe('room sensor on the property page', () => {
  it('shows the latest reading with its time and battery, and a day of history', async () => {
    render(<PropertyDetail id="sommerhus" />);

    const card = within(await screen.findByRole('region', { name: 'Rumsensor: Stue' }));
    expect(card.getByText('9,8 °C')).toBeTruthy();
    expect(card.getByText('71 %')).toBeTruthy();
    expect(card.getByText('87 %')).toBeTruthy();
    expect(card.getByText(/Inde · rumsensor · målt 7\/11 kl\. 08:00/)).toBeTruthy();
    expect(await screen.findByRole('heading', { name: 'Historik · Stue' })).toBeTruthy();
    await waitFor(() => expect(api.roomSensorHistory).toHaveBeenCalledWith('e4b063f0a1b2', 1));
  });

  it('says when the time of the reading is unknown, and when there is no reading yet', async () => {
    const [sensor] = status.sensors;
    vi.mocked(api.roomSensors).mockResolvedValue({ ...status, sensors: [{ ...sensor, measuredAtUtc: null }] });
    const { unmount } = render(<PropertyDetail id="sommerhus" />);
    expect(await screen.findByText(/Inde · rumsensor · målt på ukendt tidspunkt/)).toBeTruthy();
    unmount();

    vi.mocked(api.roomSensors).mockResolvedValue({ ...status, sensors: [{ ...sensor, temperature: null, humidity: null, measuredAtUtc: null }] });
    render(<PropertyDetail id="sommerhus" />);
    expect(await screen.findByText(/Inde · rumsensor · endnu ikke aflæst/)).toBeTruthy();
  });

  it('gives the year of a reading from another year', async () => {
    vi.setSystemTime(new Date('2027-11-08T07:05:00Z'));
    render(<PropertyDetail id="sommerhus" />);
    expect(await screen.findByText(/målt 7\/11 2026 kl\. 08:00/)).toBeTruthy();
  });

  it('says when the latest reading failed', async () => {
    vi.mocked(api.roomSensors).mockResolvedValue({ ...status, lastError: 'shelly_key_rejected' });
    render(<PropertyDetail id="sommerhus" />);

    expect(await screen.findByText(/Seneste aflæsning fejlede: Shelly Cloud afviste nøglen/)).toBeTruthy();
  });

  it.each([
    ['shelly_no_own_key', /Ejendommen mangler sin egen Shelly-nøgle/],
    ['shelly_key_rejected', /Shelly Cloud afviste nøglen/],
    ['shelly_device_not_returned', /Shelly Cloud sendte ikke sensoren/],
  ])('says why this property was not read (%s)', async (error, text) => {
    const [sensor] = status.sensors;
    vi.mocked(api.roomSensors).mockResolvedValue({ ...status, sensors: [{ ...sensor, error }, { ...sensor, id: 'e4b063f0c3d4', propertyId: 'hus', error: null }] });
    const { unmount } = render(<PropertyDetail id="sommerhus" />);
    expect(await screen.findByText(text)).toBeTruthy();
    unmount();

    render(<PropertyDetail id="hus" />);
    await screen.findByRole('region', { name: 'Rumsensor: Stue' });
    expect(screen.queryByText(/Seneste aflæsning fejlede/)).toBeNull();
  });

  it('shows nothing for a property without a sensor', async () => {
    render(<PropertyDetail id="hus" />);

    await waitFor(() => expect(api.roomSensors).toHaveBeenCalled());
    expect(screen.queryByRole('region', { name: /Rumsensor/ })).toBeNull();
  });

  it('does not ask for room sensors when the feature is off', async () => {
    vi.mocked(api.features).mockResolvedValue({ pricing: false, mcp: false, heatpump: false });
    render(<PropertyDetail id="sommerhus" />);

    await screen.findByRole('heading', { name: 'Sommerhus' });
    expect(api.roomSensors).not.toHaveBeenCalled();
  });
});
