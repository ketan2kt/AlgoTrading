export interface ChartOverlayVisibility {
  day:boolean; previous:boolean; openingRange:boolean; vwap:boolean; ema:boolean;
  structure:boolean; structureHistory:boolean; adx:boolean; chandelier:boolean;
  direction:boolean; phase:boolean; strength:boolean; zones:boolean; trendStrip:boolean;
  maturity:boolean; pullback:boolean; breakout:boolean; premium:boolean;
  agreement:boolean; opportunity:boolean; tradeHealth:boolean;
  strategyRadar:boolean; strategyAgreement:boolean; entryQuality:boolean;
  strategyBoard:boolean; combinedExposure:boolean;
}
export const terminalIndicatorKey='sarthi.chartTerminalIndicators.v2';
export function chartIndicatorDefaults(terminal:boolean):ChartOverlayVisibility {
  return {day:true,previous:!terminal,openingRange:!terminal,vwap:true,ema:true,
    structure:true,structureHistory:!terminal,adx:true,chandelier:!terminal,
    direction:terminal,phase:terminal,strength:terminal,zones:terminal,trendStrip:terminal,
    maturity:terminal,pullback:terminal,breakout:terminal,premium:terminal,
    agreement:terminal,opportunity:terminal,tradeHealth:terminal,
    strategyRadar:terminal,strategyAgreement:terminal,entryQuality:terminal,
    strategyBoard:terminal,combinedExposure:terminal};
}
export function savedChartIndicators(terminal:boolean):ChartOverlayVisibility {
  try { return readChartIndicators(localStorage.getItem(terminal ? terminalIndicatorKey : 'sarthi.chartOverlays'),terminal); }
  catch { return chartIndicatorDefaults(terminal); }
}
export function readChartIndicators(raw:string|null, terminal:boolean):ChartOverlayVisibility {
  const defaults=chartIndicatorDefaults(terminal);
  try {
    const saved:unknown=JSON.parse(raw || '{}');
    if (!saved || typeof saved!=='object' || Array.isArray(saved)) return defaults;
    for(const key of Object.keys(defaults) as (keyof ChartOverlayVisibility)[]) {
      const value=(saved as Record<string,unknown>)[key];
      if(typeof value==='boolean')defaults[key]=value;
    }
  } catch { /* Invalid local preferences cannot prevent chart rendering. */ }
  return defaults;
}
