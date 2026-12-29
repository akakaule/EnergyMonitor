import { useState } from 'react';
import { api, errorText, type Health, type PropertySummary, type Temperature } from './api';
import { BarChart } from './BarChart';
import { AlertList, ErrorNote, StatusBadge, useLoad } from './common';
import { addDays, age, celsius, dateTime, dayRange, humidity, kWh, longDate, measuredAt, percent, shortDate } from './format';
import { approxKr } from './Pricing';
import { PriceCards } from './Prices';

/** The approximate price of a span of days, or a dash while it loads or cannot be had. */
function Approx({ id, from, to }: { id: string; from: string; to: string }) {
  const estimate = useLoad(() => api.estimate(id, from, to), `estimate|${id}|${from}|${to}`);
  return <span>{estimate.data ? approxKr(estimate.data.total) : '–'}</span>;
}

function Deviation({ p }: { p: PropertySummary }) {
  if (!p.latestComplete) return null;
  if (p.latestDuringVisit) return <p className="card-compare muted">Døgnet var under et besøg og sammenlignes ikke</p>;
  if (!p.hasBaseline || p.baseline === null || p.deviationPercent === null) {
    return <p className="card-compare muted">Utilstrækkelig historik til sammenligning</p>;
  }
  // The arrow is drawn by the style sheet; the sign in the text already says the same in words.
  const direction = Math.round(p.deviationPercent) > 0 ? ' delta-up' : Math.round(p.deviationPercent) < 0 ? ' delta-down' : '';
  return (
    <p className={`card-compare${direction}`}>
      {percent(p.deviationPercent)} i forhold til median {kWh(p.baseline)}
    </p>
  );
}

/** An indoor reading older than this is shown with its time, as after a Sensibo outage. */
const INDOOR_FRESH_MS = 60 * 60 * 1000;

function Reading({ label, t, alwaysWhen, withHumidity = false }: { label: string; t: Temperature; alwaysWhen: boolean; withHumidity?: boolean }) {
  // The moment the card was drawn; the overview is fetched again whenever it is opened.
  const [drawnAt] = useState(() => Date.now());
  const old = t.measuredAtUtc === null || drawnAt - new Date(t.measuredAtUtc).getTime() > INDOOR_FRESH_MS;
  const note = t.online === false ? 'offline' : alwaysWhen || old ? measuredAt(t.measuredAtUtc) : null;
  return (
    <span className="temp">
      {label} <strong>{celsius(t.celsius)}</strong>
      {withHumidity && t.humidity != null && <> · <strong>{humidity(t.humidity)}</strong></>}
      {note && <span className="temp-when"> · {note}</span>}
    </span>
  );
}

/** Indoor from the linked heat pump, room from the room sensor, outdoor from the weather service; whichever the property has. */
function Temperatures({ p }: { p: PropertySummary }) {
  if (!p.indoor && !p.room && !p.outdoor) return null;
  return (
    <p className="card-temps">
      {p.indoor && <Reading label="Inde" t={p.indoor} alwaysWhen={false} />}
      {/* The sensor sleeps between reports, so an hour-old reading is normal; its time then says how old. */}
      {p.room && <Reading label="Rum" t={p.room} alwaysWhen={false} withHumidity />}
      {/* Outdoor is fetched with the syncs, so its hour is always shown. */}
      {p.outdoor && <Reading label="Ude" t={p.outdoor} alwaysWhen />}
    </p>
  );
}

/** "Vi er i Sommerhus" and back. While a visit lasts, its days are not judged by the consumption alarms. */
function VisitControl({ p, onChanged }: { p: PropertySummary; onChanged?: () => void }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const set = async (present: boolean) => {
    setBusy(true);
    setError(null);
    try {
      await api.setVisit(p.id, present);
      onChanged?.();
    } catch (e) {
      setError(errorText(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="card-visit">
      {p.visit ? (
        <>
          <p className="note note-info">
            I er i {p.name} siden {dateTime(p.visit.startedAtUtc)}. Forbrugsalarmerne og alarmen for temperaturfald er sat på pause, og døgnene indgår ikke i medianen.
          </p>
          <button type="button" className="button button-secondary" disabled={busy} onClick={() => set(false)}>Vi er taget hjem</button>
        </>
      ) : (
        <button type="button" className="button button-secondary" disabled={busy} onClick={() => set(true)}>Vi er i {p.name}</button>
      )}
      {error && <p className="note note-error" role="alert">{error}</p>}
    </div>
  );
}

export function PropertyCard({ p, pricing = false, onChanged }: { p: PropertySummary; pricing?: boolean; onChanged?: () => void }) {
  const latest = p.latestComplete?.date;
  const cost = (days: number) =>
    pricing && latest ? <p className="sum-cost"><Approx id={p.id} from={addDays(latest, -(days - 1))} to={latest} /></p> : null;
  // The day's card is the link as a whole (its ::before covers the card), and the visit button sits above it.
  // The sums and the chart are cards of their own beside and below it.
  return (
    <div className="property">
    <article className="card card-link">
      <div className="card-head">
        <h2>
          <a className="card-target" href={`#/ejendom/${p.id}`} aria-label={`${p.name}: ${p.statusLabel}. Åbn detaljer`}>{p.name}</a>
        </h2>
        <StatusBadge status={p.status} label={p.statusLabel} />
      </div>
      <Temperatures p={p} />

      {p.latestComplete ? (
        <>
          <p className="hero">{kWh(p.latestComplete.kWh)}</p>
          {pricing && <p className="hero-cost"><Approx id={p.id} from={p.latestComplete.date} to={p.latestComplete.date} /></p>}
          <p className="card-date">Seneste komplette døgn · {longDate(p.latestComplete.date)}</p>
          <Deviation p={p} />
        </>
      ) : (
        <>
          <p className="hero hero-empty">–</p>
          <p className="card-date">
            {p.hasMeteringPoint ? 'Ingen komplette døgn modtaget endnu' : 'Intet målepunkt er tilknyttet'}
          </p>
        </>
      )}

      {p.pendingDays.length > 0 && (
        <p className="note note-info">Data for {dayRange(p.pendingDays)} er endnu ikke komplette.</p>
      )}
      {p.isStale && p.latestComplete && (
        <p className="note note-warn">Nyeste komplette måling er {age(p.dataAgeHours)}.</p>
      )}

      {p.isHolidayHome && <VisitControl p={p} onChanged={onChanged} />}

      <p className="card-foot">
        Synkroniseret {dateTime(p.lastSuccessfulSyncUtc)}
        {p.latestComplete ? ` · nyeste komplette måling ${age(p.dataAgeHours)}` : ''}
        {!p.monitoringEnabled ? ' · overvågning på pause' : ''}
      </p>
    </article>

      <section className="card sum-card">
        <h3>Seneste 7 døgn</h3>
        <p className="sum-value">{kWh(p.sum7)}</p>
        {cost(7)}
      </section>
      <section className="card sum-card">
        <h3>Seneste 30 døgn</h3>
        <p className="sum-value">{kWh(p.sum30)}</p>
        {cost(30)}
      </section>
      {p.latestComplete && (p.sum7 === null || p.sum30 === null) && (
        <p className="muted small property-wide">Summer vises kun, når alle døgn i perioden er komplette.</p>
      )}

      {p.sparkline.length > 0 && (
        <section className="card property-wide">
          <h3 className="card-title">Forbrug pr. døgn</h3>
          <p className="muted small">Seneste {p.sparkline.length} komplette døgn · kWh</p>
          <BarChart
            height={240}
            maxBarWidth={56}
            ariaLabel={`Forbrug de seneste ${p.sparkline.length} komplette døgn, ${shortDate(p.sparkline[0].date)} til ${shortDate(p.sparkline[p.sparkline.length - 1].date)}`}
            bars={p.sparkline.map((d) => ({ key: d.date, label: shortDate(d.date), title: longDate(d.date), value: d.kWh, state: 'complete' as const }))}
            reference={p.hasBaseline && p.baseline !== null ? { value: p.baseline, label: `Median ${kWh(p.baseline)}` } : null}
            // The latest day stands out, so the bar can be tied to the large number above.
            selectedKey={p.sparkline[p.sparkline.length - 1].date}
          />
        </section>
      )}
    </div>
  );
}

function SourceNote({ health }: { health: Health }) {
  if (health.lastSync?.status === 'Failed') {
    return <p className="note note-warn">Seneste synkronisering fejlede ({health.lastSync.errorCode ?? 'ukendt fejl'}). Viste tal er fra {dateTime(health.lastSuccessfulSyncUtc)}.</p>;
  }
  if (health.token.state === 'expired') return <p className="note note-warn">Eloverblik-adgangsnøglen er udløbet og skal fornyes.</p>;
  if (health.token.state === 'expiring') return <p className="note note-info">Eloverblik-adgangsnøglen udløber om {health.token.daysLeft} dage.</p>;
  return null;
}

const CHOSEN_KEY = 'overview.property';

function readChosen(): string | null {
  try {
    return localStorage.getItem(CHOSEN_KEY);
  } catch {
    return null;
  }
}

/** Remembers which property the overview shows, so the way back from its details lands on it. */
export function writeChosen(id: string): void {
  try {
    localStorage.setItem(CHOSEN_KEY, id);
  } catch {
    // Storage can be unavailable (private mode); the choice then lasts for this visit.
  }
}

export function Overview() {
  const properties = useLoad(() => api.properties(), 'properties');
  const alerts = useLoad(() => api.alerts('open'), 'alerts');
  const health = useLoad(() => api.health(), 'health');
  const features = useLoad(() => api.features(), 'features');

  // With more than one property the overview shows one at a time, chosen at the top and remembered.
  const [chosenId, setChosenId] = useState(readChosen);
  const all = properties.data ?? [];
  const chosen = all.find((p) => p.id === chosenId) ?? all[0];
  const shown = chosen ? [chosen] : [];

  const open = alerts.data?.length ?? 0;

  return (
    <>
      <div className="page-head">
        {all.length > 1 ? (
          <h1 className="property-pick">
            <select
              aria-label="Ejendom"
              value={chosen.id}
              onChange={(e) => {
                setChosenId(e.target.value);
                writeChosen(e.target.value);
              }}
            >
              {all.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
            </select>
          </h1>
        ) : (
          <h1>Oversigt</h1>
        )}
        {alerts.data && (
          <p className={open > 0 ? 'page-status page-status-open' : 'page-status'}>
            {open === 0 ? 'Ingen aktive alarmer' : open === 1 ? '1 aktiv alarm' : `${open} aktive alarmer`}
          </p>
        )}
      </div>
      {properties.error && <ErrorNote message={properties.error} onRetry={properties.reload} />}
      {health.data && <SourceNote health={health.data} />}
      {properties.loading && !properties.data && <p className="muted">Henter…</p>}

      <div>
        {shown.map((p) => <PropertyCard key={p.id} p={p} pricing={features.data?.pricing ?? false} onChanged={properties.reload} />)}
      </div>
      {properties.data?.length === 0 && (
        <p className="note note-info">Der er ikke oprettet nogen ejendomme endnu. Opret dem under Indstillinger.</p>
      )}

      {features.data?.pricing && properties.data && <PriceCards properties={shown} />}

      <section>
        <h2 className="section-title">
          Aktive alarmer
          {open > 0 && <span className="count" aria-hidden="true">{open}</span>}
        </h2>
        {alerts.error ? (
          <ErrorNote message={alerts.error} onRetry={alerts.reload} />
        ) : (
          <AlertList
            alerts={alerts.data ?? []}
            showProperty
            onChanged={() => {
              alerts.reload();
              properties.reload();
            }}
          />
        )}
      </section>
    </>
  );
}
