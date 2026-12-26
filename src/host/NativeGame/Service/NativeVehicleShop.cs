using MetalMax3.NativeGame.Entity.Vehicle;

namespace MetalMax3.NativeGame.Service;

internal static partial class NativeVehicleWorkshop
{
    internal readonly record struct Grade(string Label,int Offset,int Current,int Min,int Max,bool Enabled)
    {
        public override string ToString()=>Enabled?$"{Label} {Min}～{Max}":$"{Label} 不可改";
    }

    internal sealed record ShopRules(int BaseFee,int MinWeight,int MaxWeight,Grade[] Grades)
    {
        internal bool AllowsWeight(int hundredths)=>hundredths>=MinWeight && hundredths<=MaxWeight;

        // 02042BD4 按当前档起步，即使降档也逐步递增计费索引。只报价，不扣款。
        // targets 的顺序与 Grades 一致，不包括独立调试的星级。
        internal int Quote(params int[] targets)
        {
            if(targets.Length!=Grades.Length)throw new ArgumentException("请按改造店的显示顺序传入各项目标档。");
            int total=0;
            for(int i=0;i<targets.Length;i++)
            {
                var g=Grades[i];
                int target=targets[i];
                if(target==g.Current)continue;
                if(!g.Enabled || target<g.Min || target>g.Max)throw new ArgumentOutOfRangeException(nameof(targets),g.ToString());
                for(int step=1;step<=Math.Abs(target-g.Current);step++)
                {
                    int index=Math.Abs(g.Current+step);
                    int twice=index switch {>=1 and <=3=>2,4 or 5=>5,>=6 and <=8=>10,_=>20};
                    total=checked(total+BaseFee*twice/2);
                }
            }
            return total;
        }
    }

    /// <summary>合并中文版原版店铺打开时的档位和基础费用，单位 G 和 0.01t。无写操作。</summary>
    internal static ShopRules? Shop(NativeVehicleEquipment part)
    {
        var r=part.Raw;
        if(r.Count!=Width || r[9]>3 || !VehicleEquipmentCatalog.Records.TryGetValue(part.ItemId,out var d))return null;
        int category=VehicleEquipmentCatalog.Get(part.ItemId)!.Category;
        int Signed(int p)=>unchecked((sbyte)r[p]);
        Grade Percent(string label,int offset,int value,int limit,bool dynamic)
        {
            int current=Signed(offset);
            if(value==0 || limit==0)return new(label,offset,current,current,current,false);
            int max=unchecked((sbyte)((limit-value)*20/value));
            // 武器攻击、引擎和 C 装置防御另做逐级重算，不能套用到武器防御。
            if(dynamic)
            {
                int actual=r[12]+256*r[13];
                if(offset==2)actual=r[10]+256*r[11];
                int basic=value*VehicleEquipmentCatalog.GetStarPercent(r[9])/100;
                if(limit-actual<=value/20)max=current;
                else for(int n=current+1;n<=max;n++)
                    if(basic*(100+5*n)/100+5*r[5]>limit){max=n-1;break;}
            }
            return new(label,offset,current,-10,max,true);
        }
        Grade Add(string label,int offset,int value,int limit,int step,bool noDecrease=false)
        {
            int current=Signed(offset);
            int min=noDecrease?current:-(value/(step==1?2:step));
            return limit==0?new(label,offset,current,current,current,false):
                new(label,offset,current,min,unchecked((sbyte)((limit-value)/step)),true);
        }
        Grade[] grades=category switch
        {
            11=>[Percent("防御",2,d[42],d[43],false),Add("特殊弹仓",4,d[44],d[45],5,true)],
            12=>[Percent("防御",2,d[4],d[5],true)],
            13=>[Add("命中",3,d[6],d[8],1),Add("回避",4,d[7],d[9],1),Percent("防御",2,d[4],d[5],true)],
            >=14 and <=16=>[Percent("攻击",3,Word(d,6),Word(d,18),true),Percent("防御",2,d[4],d[5],false),Add("弹仓",4,d[13],d[17],5)],
            _=>[]
        };
        int weight=Word(d,2);
        return grades.Length==0?null:new(Word(d,0),weight*70/100,weight*2,grades);
    }
}
