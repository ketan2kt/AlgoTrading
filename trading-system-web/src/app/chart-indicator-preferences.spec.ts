import {chartIndicatorDefaults, readChartIndicators} from './chart-indicator-preferences';

describe('chart indicator preferences',()=>{
  it('starts the index terminal clean without removing core indicators',()=>{
    expect(chartIndicatorDefaults(true)).toEqual({day:true,previous:false,openingRange:false,vwap:true,ema:true,structure:true,structureHistory:false,adx:true,chandelier:false,
      direction:true,phase:true,strength:true,zones:true,trendStrip:true,
      maturity:true,pullback:true,breakout:true,premium:true,agreement:true,opportunity:true,tradeHealth:true,
      strategyRadar:true,strategyAgreement:true,entryQuality:true,strategyBoard:true,combinedExposure:true});
    expect(chartIndicatorDefaults(false).chandelier).toBe(true);
  });
  it('keeps existing choices when adding the five optional direction overlays',()=>{
    expect(readChartIndicators('{"adx":false,"zones":false}',true)).toMatchObject({
      adx:false,zones:false,direction:true,phase:true,strength:true,trendStrip:true});
    expect(chartIndicatorDefaults(false)).toMatchObject({direction:false,phase:false,strength:false,zones:false,trendStrip:false});
  });
  it('retains explicit selections and ignores invalid stored preferences',()=>{
    expect(readChartIndicators('{"chandelier":true,"adx":false,"day":"false"}',true)).toMatchObject({chandelier:true,adx:false,day:true});
    for(const raw of [null,'invalid','null','[]'])expect(readChartIndicators(raw,true)).toEqual(chartIndicatorDefaults(true));
  });
});
