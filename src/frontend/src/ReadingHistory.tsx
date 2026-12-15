import { useState, type ReactNode } from 'react';
import type { RawHistory } from './api';
import { ErrorNote, useLoad, usePolling } from './common';
import { celsius, humidity } from './format';
import { LineChart, pointTime } from './LineChart';
import { normalizeHistory, rangeLabel, tableRows } from './sensibo';

const REFRESH_MS = 10 * 60_000;

interface Props {
  /** Identifies what is shown, so a cached history is never shown for another device. */
  cacheKey: string;
  load: (days: number) => Promise<RawHistory | null | undefined>;
  /** The ranges offered, in days; the first is chosen at the start. */
  ranges: number[];
  note?: ReactNode;
  /** Converts a temperature in °C for display. */
  convert?: (celsius: number) => number;
  formatTemperature?: (value: number) => string;
  /** Readings closer than this are always joined by the line. */
  minGapMs?: number;
  title?: string;
}

/** Temperature and humidity over a chosen range, as two charts with a shared crosshair and an optional table. */
export function ReadingHistory({ cacheKey, load, ranges, note, convert = (c) => c, formatTemperature = (v) => celsius(v), minGapMs, title = 'Historik' }: Props) {
  const [chosen, setChosen] = useState(ranges[0]);
  const days = ranges.includes(chosen) ? chosen : ranges[0];
  const history = useLoad(async () => ({ days, history: normalizeHistory(await load(days)) }), `${cacheKey}|${days}`);
  usePolling(history.reload, REFRESH_MS);
  const [hover, setHover] = useState<number | null>(null);
  const [table, setTable] = useState(false);

  const loaded = history.data;
  const shownDays = loaded?.days ?? days;
  const temperature = (loaded?.history.temperature ?? []).map((p) => ({ ...p, value: convert(p.value) }));
  const humidityPoints = loaded?.history.humidity ?? [];
  const empty = loaded !== null && temperature.length === 0 && humidityPoints.length === 0;

  return (
    <section className="card">
      <div className="chart-head">
        <h2>{title}</h2>
        {ranges.length > 1 && (
          <div className="segmented" role="group" aria-label="Periode">
            {ranges.map((d) => (
              <button key={d} type="button" className={d === days ? 'on' : ''} aria-pressed={d === days} onClick={() => setChosen(d)}>
                {rangeLabel(d)}
              </button>
            ))}
          </div>
        )}
      </div>
      {note && <p className="muted small">{note}</p>}
      {history.error && <ErrorNote message={history.error} onRetry={history.reload} />}
      {!loaded && !history.error && <p className="muted">Henter…</p>}
      {empty && <p className="empty">Ingen målinger i perioden.</p>}
      {loaded && !empty && (
        <>
          <div className="line-charts">
            <LineChart
              points={temperature}
              days={shownDays}
              title="Temperatur"
              series="temperature"
              format={formatTemperature}
              hoverTime={hover}
              onHover={setHover}
              minGapMs={minGapMs}
            />
            <LineChart
              points={humidityPoints}
              days={shownDays}
              title="Luftfugtighed"
              series="humidity"
              format={humidity}
              hoverTime={hover}
              onHover={setHover}
              minGapMs={minGapMs}
            />
          </div>
          <button type="button" className="link" onClick={() => setTable((t) => !t)}>
            {table ? 'Skjul tabel' : 'Vis målinger som tabel'}
          </button>
          {table && (
            <div className="table-scroll">
              <table className="table">
                <thead>
                  <tr><th>Tidspunkt</th><th className="num">Temperatur</th><th className="num">Luftfugtighed</th></tr>
                </thead>
                <tbody>
                  {tableRows({ temperature, humidity: humidityPoints }, shownDays).map((row) => (
                    <tr key={row.time}>
                      <td>{pointTime(row.time, shownDays)}</td>
                      <td className="num">{formatTemperature(row.temperature)}</td>
                      <td className="num">{humidity(row.humidity)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}
    </section>
  );
}
