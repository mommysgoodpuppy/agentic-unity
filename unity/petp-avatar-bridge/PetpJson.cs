using System;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;

// JsonUtility silently leaves out nested [Serializable] types of assemblies the project did not compile itself, which is what
// `unity_worker.py run` loads. Same output rules: public instance fields, null strings and lists as empty.
public static class PetpJson
{
    public static string ToJson(object o) { var s = new StringBuilder(1 << 16); Write(s, o, o?.GetType() ?? typeof(object)); return s.ToString(); }

    static void Write(StringBuilder s, object o, Type t)
    {
        var c = CultureInfo.InvariantCulture;
        switch (o)
        {
            case string x: Text(s, x); return;
            case bool x: s.Append(x ? "true" : "false"); return;
            case float x: s.Append(float.IsNaN(x) || float.IsInfinity(x) ? "0" : x.ToString("R", c)); return;
            case double x: s.Append(double.IsNaN(x) || double.IsInfinity(x) ? "0" : x.ToString("R", c)); return;
            case int x: s.Append(x); return;
            case Enum x: s.Append(Convert.ToInt64(x)); return;
            case IFormattable x when o.GetType().IsPrimitive: s.Append(x.ToString(null, c)); return;
            case IList l:
                s.Append('[');
                if (l is float[] f) for (int i = 0; i < f.Length; i++) { if (i > 0) s.Append(','); Write(s, f[i], typeof(float)); }
                else { bool more = false; foreach (var x in l) { if (more) s.Append(','); more = true; Write(s, x, typeof(object)); } }
                s.Append(']'); return;
            case null:
                s.Append(t == typeof(string) ? "\"\"" : typeof(IList).IsAssignableFrom(t) ? "[]" : "null"); return;
        }
        s.Append('{'); bool any = false;
        foreach (var f in o.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (f.IsNotSerialized) continue;
            if (any) s.Append(','); any = true;
            Text(s, f.Name); s.Append(':'); Write(s, f.GetValue(o), f.FieldType);
        }
        s.Append('}');
    }

    static void Text(StringBuilder s, string x)
    {
        s.Append('"');
        foreach (char k in x)
            if (k == '"' || k == '\\') s.Append('\\').Append(k);
            else if (k < 32 || k > 126) s.Append("\\u").Append(((int)k).ToString("x4"));
            else s.Append(k);
        s.Append('"');
    }
}
