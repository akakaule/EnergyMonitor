import type { AcState, Pod } from './sensibo';
import type { CostResult, PricingConfiguration } from './Pricing';
export type Quality = 'Complete' | 'Partial' | 'Missing';

export interface DayValue {
  date: string;
  kWh: number | null;
  quality: Quality;
  expectedIntervals: number;
  receivedIntervals: number;
}

export interface HourValue {
  startUtc: string;
  endUtc: string;
  kWh: number | null;
  quality: string;
}

export type Status = 'Normal' | 'Observer' | 'Alarm' | 'DataMissing';

export interface PropertySummary {
  id: string;
  name: string;
  monitoringEnabled: boolean;
  hasMeteringPoint: boolean;
  meteringPoint: string;
  status: Status;
  statusLabel: string;
  hasBaseline: boolean;
  latestComplete: DayValue | null;
  baseline: number | null;
  deviationKWh: number | null;
  deviationPercent: number | null;
  sum7: number | null;
  sum30: number | null;
  pendingDays: string[];
  isStale: boolean;
  dataAgeHours: number | null;
  lastSuccessfulSyncUtc: string | null;
  openAlerts: number;
  sparkline: DayValue[];
  /** The property's position in decimal degrees; both or neither. Used to fetch the outdoor temperature. */
  latitude?: number | null;
  longitude?: number | null;
  /** A holiday home: the overview offers a button to say that someone is there. */
  isHolidayHome?: boolean;
  /** The visit going on now; its days are left out of the consumption alarms and the median. */
  visit?: Visit | null;
  /** The latest complete day was a visit day, so it is not compared with the median. */
  latestDuringVisit?: boolean;
  /** From the linked heat pump, recorded every 15 minutes. */
  indoor?: Temperature | null;
  /** The latest finished hour from the weather service, fetched with each sync (twice a day). */
  outdoor?: Temperature | null;
  /** The Shelly device id of a room sensor in the property, read through Shelly Cloud. */
  roomSensorId?: string | null;
  /** The room sensor's latest report; a battery sensor reports on change or every few hours. */
  room?: Temperature | null;
}

export interface Visit {
  startedAtUtc: string;
}

export interface Temperature {
  celsius: number;
  /** Null when the time is unknown, which only a room sensor's can be. */
  measuredAtUtc: string | null;
  humidity?: number | null;
  online?: boolean;
}

/** One complete day in the heating analysis. `expectedKWh` is what the fitted line gives for the day's cold. */
export interface HeatingDay {
  date: string;
  kWh: number;
  outdoorC: number;
  indoorC?: number | null;
  degreeDays: number;
  expectedKWh?: number | null;
}

/** Daily consumption against degree-days: kWh = baseKWhPerDay + kWhPerDegreeDay × degree-days. */
export interface HeatingView {
  propertyId: string;
  status: 'Ok' | 'InsufficientData' | 'NoLocation';
  periodDays: number;
  baseTemperatureC: number;
  /** True when the days are measured against the indoor temperature a linked heat pump recorded. */
  usesIndoor: boolean;
  model?: { baseKWhPerDay: number; kWhPerDegreeDay: number; rSquared: number; days: number } | null;
  latest?: HeatingDay | null;
  lastWeatherSyncUtc?: string | null;
  weatherErrorCode?: string | null;
  days: HeatingDay[];
}

export interface Alert {
  id: string;
  propertyId: string;
  propertyName: string;
  ruleType: string;
  severity: 'Observer' | 'Alarm';
  state: 'Open' | 'Closed';
  label: string;
  firstDate: string;
  lastDate: string;
  observed: number | null;
  baseline: number | null;
  threshold: number | null;
  explanation: string;
  createdAtUtc: string;
  acknowledgedAtUtc: string | null;
  closedAtUtc: string | null;
}

export interface RuleParams {
  thresholdPercent: number;
  minBaselineKWh: number;
  baselineDays: number;
  minBaselineDays: number;
  escalateAfterDays: number;
  missingHours: number;
  consecutiveFailures: number;
  /** IndoorTooCold: the indoor temperature that counts as too cold. */
  minTemperatureC?: number;
  /** IndoorTooCold: how long it must stay too cold before Observer becomes Alarm. */
  sustainedMinutes?: number;
  /** HeatPumpOffline: how long the device may be silent. */
  offlineMinutes?: number;
  /** IndoorTemperatureDrop: how many degrees below the recent highest counts as a fall. */
  dropC?: number;
  /** IndoorTemperatureDrop: the hours the fall is measured over. */
  dropHours?: number;
}

/** A property's rules. IndoorTooCold, IndoorTemperatureDrop and HeatPumpOffline exist for a property with a linked heat pump. */
export type RuleType = 'LowConsumption' | 'HighConsumption' | 'MissingData' | 'IndoorTooCold' | 'IndoorTemperatureDrop' | 'HeatPumpOffline';

export interface Rule {
  id: string;
  type: RuleType;
  enabled: boolean;
  params: RuleParams;
}

export interface Health {
  serverTimeUtc: string;
  syncRunning: boolean;
  lastSync: { startedAtUtc: string; finishedAtUtc: string | null; status: string; intervalCount: number; errorCode: string | null } | null;
  lastSuccessfulSyncUtc: string | null;
  lastError: { errorCode: string | null; at: string | null } | null;
  token: { configured: boolean; expiresAtUtc: string | null; daysLeft: number | null; state: 'missing' | 'unknown' | 'expired' | 'expiring' | 'ok' };
  notifications: { channel: string; configured: boolean; pending: number; lastError: string | null };
}

export interface DailyConsumption {
  resolution: 'day';
  median: number | null;
  completeDays: number;
  items: DayValue[];
}

export interface MeteringPoint {
  meteringPointId: string;
  masked: string;
  address: string;
  type: string | null;
  readingOccurrence: string | null;
}

export interface NotificationSettings {
  dailyReportEnabled: boolean;
  recipients: string[];
  /** Send tomorrow's electricity prices on the days they stand out. */
  tomorrowPricesEnabled: boolean;
}

export interface Me {
  name: string;
  role: 'admin' | 'viewer';
}

/** "Ca. pris": always a total; what is assumed is listed in `assumptions`. Amounts in DKK, components excl. VAT. */
export interface Estimate {
  fromUtc: string;
  toUtc: string;
  total: number;
  kWh: number;
  consumptionCoverage: number;
  components: Record<string, number>;
  assumptions: string[];
}

/** The price of one kWh in one hour, DKK. The parts are excl. VAT; `total` is incl. VAT and null without a price. */
export interface HourPrice {
  startUtc: string;
  endUtc: string;
  spot: number | null;
  energy: number | null;
  supplier: number;
  network: number;
  tax: number;
  vat: number | null;
  total: number | null;
}

export interface PriceWindow {
  fromUtc: string;
  toUtc: string;
  average: number;
}

export interface DayPrices {
  date: string;
  /** Pending: no prices yet, typically tomorrow before 13:00. */
  status: 'Complete' | 'Partial' | 'Pending';
  average: number | null;
  min: number | null;
  max: number | null;
  /** For today: among the hours that are not over yet. */
  cheapest: PriceWindow | null;
  mostExpensive: PriceWindow | null;
  negativeHours: number;
  hours: HourPrice[];
}

/** Hourly prices for a property. `area` is null and `days` empty when it has no electricity agreement. */
export interface PriceView {
  propertyId: string;
  area: string | null;
  kind: string | null;
  windowHours: number;
  assumptions: string[];
  lastPriceSyncUtc: string | null;
  days: DayPrices[];
}

export interface Features {
  pricing: boolean;
  mcp: boolean;
  heatpump: boolean;
  /** Room sensors (Shelly Cloud) are on. Older servers leave it out. */
  roomSensor?: boolean;
}

/** A property's room sensor as of the server's last collection; the reading is null until it has been read. */
export interface RoomSensor {
  id: string;
  propertyId: string;
  /** The name given in the Shelly app. */
  name: string | null;
  temperature: number | null;
  humidity: number | null;
  /** Battery charge in percent. */
  battery: number | null;
  /** When the sensor last reported. A battery sensor sleeps between reports, so this can be hours old. Null with a reading: the time is unknown. */
  measuredAtUtc: string | null;
  /** Why this sensor was not read at the last collection, as an error code. Older servers leave it out. */
  error?: string | null;
}

export interface RoomSensorStatus {
  /** Whether the server has a Shelly Cloud key and server. */
  configured: boolean;
  lastSuccessAtUtc: string | null;
  lastAttemptAtUtc: string | null;
  /** An error code, explained by `errorText`. */
  lastError: string | null;
  intervalMinutes: number;
  sensors: RoomSensor[];
}

/** A heat pump as of the server's last background collection. */
export interface HeatPumpDevice {
  id: string;
  name: string;
  propertyId: string | null;
  temperature: number | null;
  humidity: number | null;
  measuredAtUtc: string | null;
  /** When Sensibo last heard from the device. */
  lastSeenUtc: string | null;
  online: boolean;
  on: boolean | null;
  mode: string | null;
  targetTemperature: number | null;
  temperatureUnit: string | null;
}

export interface HeatPumpStatus {
  /** Whether the server has a Sensibo API key. */
  configured: boolean;
  lastSuccessAtUtc: string | null;
  lastAttemptAtUtc: string | null;
  /** An error code, explained by `errorText`. */
  lastError: string | null;
  /** The oldest measurement the server has recorded; longer history ranges need it. */
  oldestUtc: string | null;
  intervalMinutes: number;
  devices: HeatPumpDevice[];
}

export interface RawHistory {
  temperature: { time: string; value: number }[];
  humidity: { time: string; value: number }[];
}

/** Sensibo's answer to a new AC state. */
export interface AcStateResult {
  status?: string;
  acState?: AcState;
  failureReason?: string | null;
}

export class ApiError extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
  ) {
    super(code);
  }
}

async function request<T>(method: string, url: string, body?: unknown): Promise<T> {
  const response = await fetch(url, {
    method,
    credentials: 'same-origin',
    headers: {
      // The server refuses state-changing calls without this header (CSRF protection).
      'X-Requested-With': 'EnergyMonitor',
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });

  if (response.status === 401) {
    // Not signed in: go through the server's sign-in and come back to where we were.
    const here = window.location.pathname + window.location.hash;
    window.location.assign(`/auth/login?returnUrl=${encodeURIComponent(here)}`);
    throw new ApiError(401, 'unauthenticated');
  }

  if (!response.ok) {
    let code = `http_${response.status}`;
    try {
      const problem = (await response.json()) as { error?: string };
      if (problem.error) code = problem.error;
    } catch {
      // No JSON body: keep the status code.
    }
    throw new ApiError(response.status, code);
  }

  if (response.status === 204 || response.status === 202) return undefined as T;
  return (await response.json()) as T;
}

const POD_FIELDS = 'id,room,acState,measurements,mainMeasurementsSensor,remoteCapabilities,connectionStatus,temperatureUnit,smartMode,timer';

/** Sensibo's API, reached through the server, which adds the key. Sensibo wraps every answer in `result`. */
async function sensibo<T>(method: string, path: string, body?: unknown): Promise<T> {
  return (await request<{ result?: T } | undefined>(method, `/api/heatpump/sensibo/${path}`, body))?.result as T;
}

const pod = (id: string, suffix: string) => `pods/${encodeURIComponent(id)}${suffix}`;

export const api = {
  features: () => request<Features>('GET', '/api/features'),
  heatpump: () => request<HeatPumpStatus>('GET', '/api/heatpump'),
  roomSensors: () => request<RoomSensorStatus>('GET', '/api/roomsensors'),
  roomSensorHistory: (deviceId: string, days: number) =>
    request<RawHistory>('GET', `/api/roomsensors/history/${encodeURIComponent(deviceId)}?days=${days}`),
  heatpumpHistory: (deviceId: string, days: number) =>
    request<RawHistory>('GET', `/api/heatpump/history/${encodeURIComponent(deviceId)}?days=${days}`),
  pods: async () => (await sensibo<Pod[] | undefined>('GET', `users/me/pods?fields=${POD_FIELDS}`)) ?? [],
  /** The last 24 hours, straight from Sensibo. */
  liveHistory: (deviceId: string) => sensibo<RawHistory | undefined>('GET', pod(deviceId, '/historicalMeasurements?days=1')),
  setAcState: (deviceId: string, acState: AcState) => sensibo<AcStateResult | undefined>('POST', pod(deviceId, '/acStates'), { acState }),
  setTimer: (deviceId: string, minutesFromNow: number, acState: AcState) =>
    sensibo<unknown>('PUT', pod(deviceId, '/timer/'), { minutesFromNow, acState }),
  cancelTimer: (deviceId: string) => sensibo<unknown>('DELETE', pod(deviceId, '/timer/')),
  setClimateReact: (deviceId: string, enabled: boolean) => sensibo<unknown>('PUT', pod(deviceId, '/smartmode'), { enabled }),
  saveHeatpumpLinks: (links: { deviceId: string; propertyId: string | null }[]) =>
    request<void>('PUT', '/api/admin/heatpump/links', { links }),
  collectHeatpump: () => request<void>('POST', '/api/admin/heatpump/collect'),
  priceStatus: (id: string, from: string, to: string) => request<{ sources: { source: string; lastSuccessUtc: string | null; errorCode: string | null }[] }>('GET', `/api/energy/${id}/status?from=${from}&to=${to}`),
  costs: (id: string, from: string, to: string) => request<CostResult>('GET', `/api/energy/${id}/costs?from=${from}&to=${to}`),
  estimate: (id: string, from: string, to: string) => request<Estimate>('GET', `/api/energy/${id}/estimate?from=${from}&to=${to}`),
  prices: (id: string, from: string, to: string) => request<PriceView>('GET', `/api/energy/${id}/prices?from=${from}&to=${to}`),
  pricing: (id: string) => request<PricingConfiguration>('GET', `/api/energy/${id}/configuration`),
  savePricing: (id: string, config: PricingConfiguration) => request<void>('PUT', `/api/energy/${id}/configuration`, config),
  me: () => request<Me>('GET', '/api/me'),
  properties: () => request<PropertySummary[]>('GET', '/api/properties'),
  daily: (id: string, from: string, to: string) =>
    request<DailyConsumption>('GET', `/api/properties/${id}/consumption?from=${from}&to=${to}&resolution=day`),
  hourly: (id: string, day: string) =>
    request<{ items: HourValue[] }>('GET', `/api/properties/${id}/consumption?from=${day}&to=${day}&resolution=hour`),
  alerts: (state?: 'open' | 'closed') => request<Alert[]>('GET', `/api/alerts${state ? `?state=${state}` : ''}`),
  propertyAlerts: (id: string) => request<Alert[]>('GET', `/api/properties/${id}/alerts`),
  acknowledge: (id: string) => request<void>('POST', `/api/alerts/${encodeURIComponent(id)}/acknowledge`),
  rules: (id: string) => request<Rule[]>('GET', `/api/properties/${id}/rules`),
  saveRule: (id: string, rule: Rule) =>
    request<void>('PUT', `/api/properties/${id}/rules/${rule.id}`, { enabled: rule.enabled, params: rule.params }),
  health: () => request<Health>('GET', '/api/system/health'),
  sync: () => request<void>('POST', '/api/admin/sync'),
  testNotification: () => request<{ ok: boolean }>('POST', '/api/admin/notifications/test'),
  notificationSettings: () => request<NotificationSettings>('GET', '/api/admin/settings/notifications'),
  saveNotificationSettings: (settings: NotificationSettings) =>
    request<void>('PUT', '/api/admin/settings/notifications', settings),
  reportPreview: () => request<{ text: string }>('GET', '/api/admin/report'),
  meteringPoints: () => request<MeteringPoint[]>('GET', '/api/admin/metering-points'),
  createProperty: (name: string, meteringPointId: string | null) =>
    request<{ id: string }>('POST', '/api/admin/properties', { name, meteringPointId, monitoringEnabled: true }),
  /** `roomSensorId` undefined leaves the room sensor as it is, and empty removes it. */
  saveProperty: (
    id: string,
    name: string,
    meteringPointId: string | null,
    monitoringEnabled: boolean,
    position: { latitude: number; longitude: number } | null,
    isHolidayHome: boolean,
    roomSensorId?: string,
  ) =>
    request<void>('PUT', `/api/admin/properties/${id}`, {
      name, meteringPointId, monitoringEnabled, latitude: position?.latitude ?? null, longitude: position?.longitude ?? null, isHolidayHome, roomSensorId,
    }),
  setVisit: (id: string, present: boolean) => request<{ visit: Visit | null }>('PUT', `/api/properties/${id}/visit`, { present }),
  heating: (id: string, days: number) => request<HeatingView>('GET', `/api/properties/${id}/heating?days=${days}`),
  deleteData: (id: string) => request<void>('DELETE', `/api/admin/properties/${id}/data`),
};

const ERRORS: Record<string, string> = {
  invalid_pricing: 'Prisopsætningen indeholder ugyldige eller overlappende gyldighedsperioder, enheder eller satser.',
  invalid_range: 'Vælg en gyldig periode på højst 90 dage.',
  http_403: 'Du har ikke adgang til dette.',
  sync_running: 'En synkronisering kører allerede.',
  invalid_params: 'En eller flere værdier er uden for det tilladte interval.',
  invalid_recipients: 'Modtagere skal være Telegram chat-id’er (tal) eller @kanalnavne.',
  invalid_location: 'Positionen skal være en breddegrad (−90 til 90) og en længdegrad (−180 til 180), f.eks. 55,93 og 11,60.',
  weather_rate_limited: 'Vejrtjenesten begrænser antallet af kald lige nu.',
  weather_unreachable: 'Der er ingen forbindelse til vejrtjenesten.',
  invalid_name: 'Navnet skal udfyldes og må højst være 40 tegn.',
  invalid_metering_point: 'Målepunkts-id skal være 18 cifre.',
  name_taken: 'Der findes allerede en ejendom med det navn.',
  token_invalid: 'Eloverblik afviste adgangsnøglen. Den skal fornyes.',
  token_missing: 'Der er ikke registreret en Eloverblik-adgangsnøgle.',
  http_429: 'Eloverblik begrænser antallet af kald lige nu. Prøv igen senere.',
  http_503: 'Eloverblik (DataHub) er midlertidigt utilgængelig.',
  network_error: 'Der er ingen forbindelse til Eloverblik.',
  unknown_property: 'Ejendommen findes ikke.',
  property_taken: 'En ejendom kan kun have én varmepumpe.',
  internal_error: 'Serveren kunne ikke gemme målingerne. Se loggen.',
  sensibo_not_configured: 'Der er ikke sat en Sensibo API-nøgle op på serveren.',
  sensibo_key_rejected: 'Sensibo afviste API-nøglen. Den skal udskiftes på serveren.',
  sensibo_rate_limited: 'Sensibo begrænser antallet af kald lige nu. Vent et minut, og prøv igen.',
  sensibo_not_found: 'Sensibo kan ikke finde varmepumpen.',
  sensibo_error: 'Sensibo svarede med en fejl. Prøv igen om lidt.',
  sensibo_unreachable: 'Der er ingen forbindelse til Sensibo.',
  sensibo_timeout: 'Sensibo svarede ikke i tide. Prøv igen.',
  sensibo_bad_request: 'Sensibo afviste værdien. Varmepumpen understøtter den måske ikke.',
  invalid_room_sensor: 'Rumsensorens enheds-id må kun have bogstaver, tal, - og _ (f.eks. e4b063f0a1b2).',
  shelly_not_configured: 'Der er ikke sat en Shelly Cloud-nøgle og server op på serveren.',
  shelly_key_rejected: 'Shelly Cloud afviste nøglen. Den skal udskiftes på serveren (den skifter, når kodeordet til Shelly-kontoen skiftes).',
  shelly_no_own_key: 'Ejendommen mangler sin egen Shelly-nøgle på serveren, og den fælles nøgle gav ikke sensoren. Er nøglen sat, så kontrollér enheds-id’et.',
  shelly_device_not_returned: 'Shelly Cloud sendte ikke sensoren. Ejendommens nøgle giver ikke adgang til den, eller enheds-id’et er forkert.',
  shelly_rate_limited: 'Shelly Cloud begrænser antallet af kald lige nu.',
  shelly_error: 'Shelly Cloud svarede med en fejl. Der prøves igen ved næste aflæsning.',
  shelly_unreachable: 'Der er ingen forbindelse til Shelly Cloud.',
  shelly_timeout: 'Shelly Cloud svarede ikke i tide.',
  collect_running: 'Målingerne hentes allerede.',
  invalid_device: 'En af varmepumperne findes ikke længere. Hent siden igen.',
  invalid_days: 'Vælg et gyldigt antal dage.',
};

/** A message a person can act on for an error code from the server; unknown codes are shown as they are. */
export function codeText(code: string): string {
  return ERRORS[code] ?? `Der opstod en fejl (${code}).`;
}

/** A message a person can act on; unknown codes are shown as they are. */
export function errorText(error: unknown): string {
  if (error instanceof ApiError) return codeText(error.code);
  return 'Der er ingen forbindelse til serveren.';
}
